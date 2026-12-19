using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>侧边栏浮层里展示的一条待确认请求：问题文本 + 可点的选项（与页面按钮一一对应）。</summary>
public sealed record PendingRequestOption(string Id, string Text);

/// <summary>
/// 一条待确认请求。Id 是检测脚本给页面容器打的临时标记（data-muse-pending-req），
/// 仅在同一页面生命周期内有效；跨轮询比对请用 StableKey。
/// </summary>
public sealed record PendingRequest(string Id, string Question, IReadOnlyList<PendingRequestOption> Options)
{
    public string StableKey => PendingRequestDetector.ComputeStableKey(Question, Options);
}

/// <summary>
/// muse.ai 页面「待确认请求」检测器（启发式）：
/// - 检测脚本在页面内查找三档容器：A 审批卡（aria-label 命中批准/审批/需要审核，与
///   TaskProbeHelper.hasVisibleApprovalPrompt 在用的同一套选择器，可信度最高）；
///   B 对话框（dialog/alertdialog 且含确认族按钮）；C 选项组（radiogroup / 带 aria-label 的
///   group / listbox / 类名含 approval|permission|confirm|question|option 等提示，且含问题文本与 ≥2 个按钮）。
/// - 命中后给容器与选项元素打 data-muse-pending-* 标记，确认时按标记+文本双重校验再 click，
///   对不上就返回 stale，由上层重新检测刷新，绝不盲点。
/// - DOM 结构无法在未登录实机上验证：选择器集中在本类常量里，页面改版时只改这里。
/// </summary>
public static class PendingRequestDetector
{
    public const string ScriptVersion = "1.0-launcher";

    /// <summary>主窗口轮询间隔（秒）：规格要求约 5 秒。</summary>
    public const int PollIntervalSeconds = 5;

    public const int MaxRequests = 6;
    public const int MaxOptionsPerRequest = 8;
    public const int MaxQuestionLength = 300;
    public const int MaxOptionLength = 120;

    // ===== 可配置 DOM 选择器（启发式，依据见类注释） =====

    /// <summary>A 档：审批请求卡。与 TaskProbeHelper 的审批可见性判定共用同一组 aria-label 依据。</summary>
    public const string ApprovalCardSelector =
        "[role=\"group\"][aria-label*=\"批准请求\"],[role=\"group\"][aria-label*=\"审批请求\"]," +
        "[role=\"group\"][aria-label*=\"approval request\" i]," +
        "section[aria-label=\"需要审核\"],section[aria-label*=\"Needs review\" i]";

    /// <summary>B 档：模态对话框容器。</summary>
    public const string DialogSelector = "[role=\"dialog\"],[role=\"alertdialog\"]";

    /// <summary>C 档：选项组容器（语义角色 + 类名提示）。</summary>
    public const string OptionGroupSelector =
        "[role=\"radiogroup\"],[role=\"group\"][aria-label],[role=\"listbox\"]," +
        "[class*=\"approval\"],[class*=\"permission\"],[class*=\"confirm\"],[class*=\"question\"],[class*=\"option\"]";

    /// <summary>容器内可作为「选项」的控件选择器。</summary>
    public const string OptionButtonSelector =
        "button,[role=\"button\"],[role=\"option\"],[role=\"radio\"],input[type=\"button\"],input[type=\"submit\"]";

    /// <summary>B/C 档的确认族文案门槛（JS 正则字面量）：容器内至少一个按钮命中才算待确认组件。</summary>
    public const string ConfirmWordPatternJs =
        "/(允许|批准|确认|继续|同意|授权|提交|发送|approve|allow|confirm|continue|agree|authorize|submit|send|\\byes\\b)/i";

    public static string BuildDetectScript() => DetectScript;

    /// <summary>
    /// 生成点击脚本：按 data-muse-pending-opt 标记定位元素，并核对当前文本与期望文本一致才点击。
    /// 返回脚本字符串结果 "clicked" / "stale"，用 ParseClickResult 解析。
    /// </summary>
    public static string BuildClickScript(string requestId, string optionId, string expectedText)
    {
        var rid = EscapeJsStringLiteral(requestId ?? "");
        var oid = EscapeJsStringLiteral(optionId ?? "");
        var expected = EscapeJsStringLiteral(NormalizeText(expectedText));
        return $$"""
(function () {
  'use strict';
  function norm(s) { return (s || '').replace(/\s+/g, ' ').trim(); }
  function textOf(el) {
    if (!el) return '';
    if (el.tagName === 'INPUT') return norm(el.value);
    return norm(el.innerText || el.textContent || el.getAttribute('aria-label') || '');
  }
  var el = document.querySelector('[data-muse-pending-opt="{{oid}}"]');
  if (!el || !el.isConnected) return 'stale';
  var req = el.closest ? el.closest('[data-muse-pending-req]') : null;
  if (!req || req.getAttribute('data-muse-pending-req') !== '{{rid}}') return 'stale';
  if (textOf(el) !== '{{expected}}') return 'stale';
  if (el.disabled || el.getAttribute('aria-disabled') === 'true') return 'stale';
  try { el.click(); return 'clicked'; } catch (e) { return 'stale'; }
})();
""";
    }

    /// <summary>解析 ExecuteScriptAsync 的点击脚本结果。</summary>
    public static bool ParseClickResult(string? rawScriptResult)
        => string.Equals(UnwrapScriptString(rawScriptResult), "clicked", StringComparison.Ordinal);

    /// <summary>
    /// 解析检测脚本结果（WebView2 会把字符串结果再包一层 JSON 引号，本方法负责剥壳）。
    /// 结果不可解析时返回 false（上层应保留旧状态，不要清徽标）；解析成功但无请求时 requests 为空表。
    /// </summary>
    public static bool TryParseDetectResult(string? rawScriptResult, out IReadOnlyList<PendingRequest> requests)
    {
        requests = Array.Empty<PendingRequest>();
        var json = UnwrapScriptString(rawScriptResult);
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("requests", out var array) || array.ValueKind != JsonValueKind.Array)
                return false;

            var list = new List<PendingRequest>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in array.EnumerateArray())
            {
                if (list.Count >= MaxRequests) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = GetString(item, "id");
                var question = Cap(NormalizeText(GetString(item, "question")), MaxQuestionLength);
                if (!item.TryGetProperty("options", out var optionsNode) || optionsNode.ValueKind != JsonValueKind.Array)
                    continue;
                var options = new List<PendingRequestOption>();
                var seenTexts = new HashSet<string>(StringComparer.Ordinal);
                foreach (var opt in optionsNode.EnumerateArray())
                {
                    if (options.Count >= MaxOptionsPerRequest) break;
                    if (opt.ValueKind != JsonValueKind.Object) continue;
                    var text = Cap(NormalizeText(GetString(opt, "text")), MaxOptionLength);
                    if (text.Length == 0 || !seenTexts.Add(text)) continue;
                    var oid = GetString(opt, "id");
                    options.Add(new PendingRequestOption(
                        string.IsNullOrWhiteSpace(oid) ? $"o{options.Count}" : oid, text));
                }
                if (options.Count == 0) continue;
                var request = new PendingRequest(
                    string.IsNullOrWhiteSpace(id) ? $"q{list.Count}" : id, question, options);
                if (seenKeys.Add(request.StableKey)) list.Add(request);
            }
            requests = list;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>跨轮询比对：问题与选项集合相同即视为同一批待确认请求（不看易变的 DOM 标记 Id）。</summary>
    public static bool SetsEqual(IReadOnlyList<PendingRequest>? a, IReadOnlyList<PendingRequest>? b)
    {
        var left = a ?? Array.Empty<PendingRequest>();
        var right = b ?? Array.Empty<PendingRequest>();
        if (left.Count != right.Count) return false;
        var rightKeys = new HashSet<string>(right.Select(r => r.StableKey), StringComparer.Ordinal);
        return left.All(r => rightKeys.Contains(r.StableKey));
    }

    /// <summary>问题+选项文本的稳定指纹（空白归一后哈希），供徽标变化检测与去重。</summary>
    public static string ComputeStableKey(string? question, IReadOnlyList<PendingRequestOption> options)
    {
        var builder = new StringBuilder();
        builder.Append(NormalizeText(question));
        foreach (var option in options)
            builder.Append('\u001f').Append(NormalizeText(option.Text));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash, 0, 8);
    }

    /// <summary>与 JS 端 norm() 对齐：折叠所有空白并去首尾。</summary>
    public static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch)) { pendingSpace = builder.Length > 0; continue; }
            if (pendingSpace) { builder.Append(' '); pendingSpace = false; }
            builder.Append(ch);
        }
        return builder.ToString();
    }

    /// <summary>把任意文本安全嵌进 JS 单引号字符串字面量。</summary>
    public static string EscapeJsStringLiteral(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': builder.Append("\\\\"); break;
                case '\'': builder.Append("\\'"); break;
                case '\r': builder.Append("\\r"); break;
                case '\n': builder.Append("\\n"); break;
                case '\u2028': builder.Append("\\u2028"); break;
                case '\u2029': builder.Append("\\u2029"); break;
                default: builder.Append(ch); break;
            }
        }
        return builder.ToString();
    }

    /// <summary>
    /// ExecuteScriptAsync 返回的是脚本结果的 JSON 表示：字符串结果会带一层引号与转义。
    /// 本方法把「JSON 字符串字面量」剥回原文；本身就是对象/数组/裸词时原样返回。
    /// </summary>
    public static string? UnwrapScriptString(string? raw)
    {
        if (raw == null) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"')
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.String)
                    return doc.RootElement.GetString();
            }
            catch (JsonException) { /* 落回原文返回 */ }
        }
        return raw;
    }

    private static string GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static string Cap(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private const string DetectScript = """
(function () {
  'use strict';

  var APPROVAL_CARD_SEL = '[role="group"][aria-label*="批准请求"],[role="group"][aria-label*="审批请求"],[role="group"][aria-label*="approval request" i],section[aria-label="需要审核"],section[aria-label*="Needs review" i]';
  var DIALOG_SEL = '[role="dialog"],[role="alertdialog"]';
  var GROUP_SEL = '[role="radiogroup"],[role="group"][aria-label],[role="listbox"],[class*="approval"],[class*="permission"],[class*="confirm"],[class*="question"],[class*="option"]';
  var BTN_SEL = 'button,[role="button"],[role="option"],[role="radio"],input[type="button"],input[type="submit"]';
  var RE_CONFIRM = /(允许|批准|确认|继续|同意|授权|提交|发送|approve|allow|confirm|continue|agree|authorize|submit|send|\byes\b)/i;
  var GENERIC_LABELS = ['批准请求', '审批请求', '需要审核', 'approval request', 'needs review'];
  var MAX_REQ = 6;
  var MAX_OPT = 8;

  function norm(s) { return (s || '').replace(/\s+/g, ' ').trim(); }

  function textOf(el) {
    if (!el) return '';
    if (el.tagName === 'INPUT') return norm(el.value);
    return norm(el.innerText || el.textContent || el.getAttribute('aria-label') || '');
  }

  function isVisible(el) {
    if (!el || !el.isConnected || !el.getClientRects) return false;
    if (el.disabled || el.getAttribute('aria-disabled') === 'true') return false;
    // 不查尺寸：账号窗口未选中/页面后台时 rect 全为 0，查尺寸会让审批检测恒空、
    // 自动点审批永远不触发。真隐藏由下面祖先链 display/visibility/hidden 判定。
    var node = el;
    while (node && node.nodeType === 1) {
      var cs = null;
      try { cs = window.getComputedStyle(node); } catch (e) { cs = null; }
      if (cs && (cs.display === 'none' || cs.visibility === 'hidden')) return false;
      if (node.hasAttribute && (node.hasAttribute('hidden') || node.getAttribute('aria-hidden') === 'true')) return false;
      node = node.parentElement;
    }
    return true;
  }

  function collectButtons(container) {
    var nodes = container.querySelectorAll(BTN_SEL);
    var out = [];
    var seen = {};
    for (var i = 0; i < nodes.length; i++) {
      var el = nodes[i];
      if (!isVisible(el)) continue;
      var t = textOf(el);
      if (!t || t.length > 120) continue;
      if (seen[t]) continue;
      seen[t] = true;
      out.push({ el: el, text: t });
      if (out.length >= MAX_OPT) break;
    }
    return out;
  }

  function hasConfirmButton(buttons) {
    for (var i = 0; i < buttons.length; i++) {
      if (RE_CONFIRM.test(buttons[i].text)) return true;
    }
    return false;
  }

  function questionOf(container, buttons) {
    var aria = norm(container.getAttribute('aria-label') || '');
    if (aria && aria.length > 6) {
      var lower = aria.toLowerCase();
      var generic = false;
      for (var g = 0; g < GENERIC_LABELS.length; g++) {
        if (lower.indexOf(GENERIC_LABELS[g]) !== -1) { generic = true; break; }
      }
      if (!generic) return aria.slice(0, 300);
    }
    var btnTexts = {};
    for (var i = 0; i < buttons.length; i++) btnTexts[buttons[i].text] = true;
    var heads = container.querySelectorAll('p,h1,h2,h3,h4,h5,h6,legend,label,[role="heading"]');
    for (var h = 0; h < heads.length; h++) {
      if (!isVisible(heads[h])) continue;
      var ht = textOf(heads[h]);
      if (ht && !btnTexts[ht]) return ht.slice(0, 300);
    }
    var full = textOf(container);
    for (var b = 0; b < buttons.length; b++) {
      full = full.split(buttons[b].text).join(' ');
    }
    return norm(full).slice(0, 300);
  }

  function hasQuestionText(container, buttons) {
    return questionOf(container, buttons).length >= 2;
  }

  function gather(selector, tier, out) {
    var nodes = document.querySelectorAll(selector);
    for (var i = 0; i < nodes.length; i++) {
      out.push({ el: nodes[i], tier: tier });
    }
  }

  var candidates = [];
  gather(APPROVAL_CARD_SEL, 0, candidates);
  gather(DIALOG_SEL, 1, candidates);
  gather(GROUP_SEL, 2, candidates);
  // D 档（v1.3.8）：聊天内选项卡——工人用选项按钮反问确认（如「设每天定时清理/不用定时」），
  // 容器类名是哈希、匹配不到语义选择器。找 2-4 个整句按钮的共同父级：
  // 按钮文本 4-60 字、父级文本约等于按钮文本之和、且不在输入区/导航里。
  var RE_UI_CHROME = /^(发送|停止|复制|重试|编辑|删除|分享|点赞|踩|send|stop|copy|retry|edit|share)$/i;
  var allBtns = document.querySelectorAll('button,[role="button"]');
  var byParent = new Map();
  for (var bi = 0; bi < allBtns.length; bi++) {
    var btn = allBtns[bi];
    if (!isVisible(btn)) continue;
    var bt = textOf(btn);
    if (bt.length < 4 || bt.length > 60 || RE_UI_CHROME.test(bt)) continue;
    if (btn.closest && btn.closest('header,nav,footer,form,[contenteditable="true"]')) continue;
    var parent = btn.parentElement;
    for (var up = 0; up < 2 && parent; up++) {
      if (!byParent.has(parent)) byParent.set(parent, []);
      byParent.get(parent).push(btn);
      parent = parent.parentElement;
    }
  }
  byParent.forEach(function (btns, parent) {
    var uniq = Array.from(new Set(btns));
    if (uniq.length < 2 || uniq.length > 4) return;
    var sum = 0;
    for (var i = 0; i < uniq.length; i++) sum += textOf(uniq[i]).length;
    var parentLen = textOf(parent).length;
    if (parentLen > sum + 40) return;
    candidates.push({ el: parent, tier: 3 });
  });

  // 同一元素多档命中只取最高档；容器互相嵌套时只保留最内层（更精确的那张卡）。
  var byEl = new Map();
  for (var c = 0; c < candidates.length; c++) {
    var prev = byEl.get(candidates[c].el);
    if (!prev || candidates[c].tier < prev.tier) byEl.set(candidates[c].el, candidates[c]);
  }
  var unique = Array.from(byEl.values());
  var kept = unique.filter(function (item) {
    return !unique.some(function (other) {
      return other !== item && item.el.contains(other.el);
    });
  });
  kept.sort(function (a, b) { return a.tier - b.tier; });

  var requests = [];
  for (var k = 0; k < kept.length && requests.length < MAX_REQ; k++) {
    var container = kept[k].el;
    if (!isVisible(container)) continue;
    var buttons = collectButtons(container);
    if (kept[k].tier === 0) {
      if (buttons.length < 1) continue;
    } else if (kept[k].tier === 1) {
      if (buttons.length < 1 || !hasConfirmButton(buttons)) continue;
    } else if (kept[k].tier === 3) {
      if (buttons.length < 2 || buttons.length > 4) continue;
    } else {
      if (buttons.length < 2) continue;
      if (!hasConfirmButton(buttons) && !hasQuestionText(container, buttons)) continue;
    }
    var rid = 'q' + requests.length;
    container.setAttribute('data-muse-pending-req', rid);
    var options = [];
    for (var o = 0; o < buttons.length; o++) {
      var oid = rid + 'o' + o;
      buttons[o].el.setAttribute('data-muse-pending-opt', oid);
      options.push({ id: oid, text: buttons[o].text });
    }
    requests.push({ id: rid, question: questionOf(container, buttons), options: options });
  }

  return JSON.stringify({ v: 1, requests: requests });
})();
""";
}
