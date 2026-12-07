using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>用量探针一步的结果：等待页面就绪 / 已点开设置 / 已点开用量 / 已拿到用量文案。</summary>
public enum UsageProbeState { Unknown, Waiting, ClickedSettings, ClickedUsage, Ready }

public sealed record UsageProbeStep(UsageProbeState State, string? Text, string? Detail = null);

/// <summary>
/// muse.ai「设置 → 用量」页读取探针（启发式，与 muse2api 浏览器驱动同一路线）：
/// 在该账号自己的浏览器会话里（隐藏 WebView2，与可见页同环境/同代理/同 Cookie）打开 muse.ai，
/// 逐步点开设置与用量页，命中带百分比与额度标签的容器后回传其 innerText，C# 侧用 UsageQuota 解析。
/// 每跑一步返回一个状态，宿主轮询推进；全程不触碰用户可见的标签页。
/// DOM 结构无法在未登录实机上验证：选择器与文案模式集中在本类，页面改版时只改这里。
/// </summary>
public static class UsageQuotaProbe
{
    public const string ScriptVersion = "1.1-launcher";

    /// <summary>宿主轮询间隔（毫秒）与最长等待（毫秒）：SPA 打开设置/用量都是异步渲染。</summary>
    public const int PollIntervalMs = 800;
    public const int MaxWaitMs = 45000;

    public static string BuildStepScript() => StepScript;

    /// <summary>解析一步脚本的返回值（WebView2 会再包一层 JSON 引号，复用待确认检测的剥壳逻辑）。</summary>
    public static bool TryParseStepResult(string? rawScriptResult, out UsageProbeStep step)
    {
        step = new UsageProbeStep(UsageProbeState.Unknown, null);
        var json = PendingRequestDetector.UnwrapScriptString(rawScriptResult);
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("state", out var stateNode) || stateNode.ValueKind != JsonValueKind.String)
                return false;
            var state = stateNode.GetString() switch
            {
                "ready" => UsageProbeState.Ready,
                "clicked-settings" => UsageProbeState.ClickedSettings,
                "clicked-usage" => UsageProbeState.ClickedUsage,
                "waiting" => UsageProbeState.Waiting,
                _ => UsageProbeState.Unknown,
            };
            if (state == UsageProbeState.Unknown) return false;
            string? text = null;
            if (root.TryGetProperty("text", out var textNode) && textNode.ValueKind == JsonValueKind.String)
                text = textNode.GetString();
            string? detail = null;
            if (root.TryGetProperty("detail", out var detailNode) && detailNode.ValueKind == JsonValueKind.String)
                detail = detailNode.GetString();
            if (state == UsageProbeState.Ready && string.IsNullOrWhiteSpace(text)) return false;
            step = new UsageProbeStep(state, text, detail);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private const string StepScript = """
(function () {
  'use strict';

  var RE_USAGE_LABEL = /^(用量|额度|使用量|使用情况|用量与限额|用量与额度|用量和额度|额度与用量|用量\/额度|usage|usage & limits|usage and limits|usage limits|limits|quota)$/i;
  var RE_USAGE_PREFIX = /^(用量|额度|使用情况|用量与限额|用量与额度|usage & limits|usage and limits|usage limits|usage|limits|quota)([\s·|/:\-]|$)/i;
  var RE_SETTINGS_EXACT = /^(设置|偏好设置|個人設定|个人设置|账户设置|账号设置|系统设置|settings|preferences|account settings)$/i;
  var RE_SETTINGS_WORD = /(^|[^a-z])(settings|preferences)([^a-z]|$)/i;
  var RE_DANGER = /(delete|remove|reject|deny|decline|history|log out|sign out|删除|移除|拒绝|历史|退出登录|注销)/i;
  var RE_WEEKLY = /(weekly|每周|每週|周额度|周用量|周限额|本周额度|本周用量)/i;
  var RE_TOPUP = /(additional tokens|extra tokens|bonus tokens|additional allowance|extra allowance|additional quota|extra quota|top-?up|额外|額外|附加|加购|加購|永久额度|永久額度)/i;
  var RE_USAGE_CONTEXT = /(usage|limits|quota|用量|额度|額度|使用情况)/i;
  var RE_PLAN = /(current plan|your plan|当前套餐|目前套餐|当前计划|目前計劃)/i;
  var RE_PCT = /\d{1,3}(\.\d+)?\s*%/;
  var MAX_TEXT = 20000;

  function norm(s) { return (s || '').replace(/\s+/g, ' ').trim(); }

  function textOf(el) {
    if (!el) return '';
    if (el.tagName === 'INPUT') return norm(el.value);
    return norm(el.innerText || el.textContent || '');
  }

  function namesOf(el) {
    var names = [];
    var raw = [
      el && el.getAttribute ? el.getAttribute('aria-label') : '',
      el && el.getAttribute ? el.getAttribute('title') : '',
      textOf(el)
    ];
    for (var i = 0; i < raw.length; i++) {
      var name = norm(raw[i]);
      if (name && names.indexOf(name) < 0) names.push(name);
    }
    return names;
  }

  function isVisible(el) {
    if (!el || !el.isConnected || !el.getClientRects) return false;
    if (el.disabled || el.getAttribute('aria-disabled') === 'true') return false;
    var r = el.getBoundingClientRect();
    if (!r || r.width <= 0 || r.height <= 0) return false;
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

  function result(state, text, detail) {
    var payload = { v: 1, state: state };
    if (typeof text === 'string') payload.text = text.slice(0, MAX_TEXT);
    if (typeof detail === 'string' && detail) payload.detail = detail;
    return JSON.stringify(payload);
  }

  function hasUsageContent(text) {
    return RE_PCT.test(text) && (RE_WEEKLY.test(text) || RE_TOPUP.test(text)
      || (RE_USAGE_CONTEXT.test(text) && RE_PLAN.test(text)));
  }

  // 1) 用量内容已经渲染出来：优先取包含它的对话框，其次设置/用量页主体，最后退回整页文本。
  var dialogs = document.querySelectorAll('[role="dialog"],[role="alertdialog"]');
  var sawDialog = false;
  for (var i = 0; i < dialogs.length; i++) {
    if (!isVisible(dialogs[i])) continue;
    sawDialog = true;
    var dt = dialogs[i].innerText || '';
    if (hasUsageContent(dt)) return result('ready', dt, 'dialog');
  }
  var bodyText = (document.body && document.body.innerText) || '';
  if (hasUsageContent(bodyText)
      && /(settings|preferences|usage|limits|设置|設定|用量|额度)/i.test(document.title + ' ' + location.pathname)) {
    return result('ready', bodyText, 'page');
  }

  var clickables = document.querySelectorAll('button,a,[role="button"],[role="menuitem"],[role="tab"],li');

  function isDangerous(names) {
    for (var i = 0; i < names.length; i++) if (RE_DANGER.test(names[i])) return true;
    return false;
  }

  // 2) 「用量/额度」导航项已出现（设置菜单/对话框打开后）：点它。危险项永不点。
  for (var u = 0; u < clickables.length; u++) {
    var item = clickables[u];
    if (!isVisible(item)) continue;
    var usageNames = namesOf(item);
    if (isDangerous(usageNames)) continue;
    for (var un = 0; un < usageNames.length; un++) {
      var usageName = usageNames[un];
      if (usageName.length <= 40 && (RE_USAGE_LABEL.test(usageName) || RE_USAGE_PREFIX.test(usageName))) {
        try { item.click(); } catch (e) { return result('waiting', null, 'usage-click-failed'); }
        return result('clicked-usage', null, sawDialog ? 'dialog' : 'page');
      }
    }
  }

  // 3) 还没打开设置：找设置入口（齿轮按钮的 aria-label/title 或短文案）点开。危险项永不点。
  for (var s = 0; s < clickables.length; s++) {
    var btn = clickables[s];
    if (!isVisible(btn)) continue;
    var settingNames = namesOf(btn);
    if (isDangerous(settingNames)) continue;
    for (var sn = 0; sn < settingNames.length; sn++) {
      var settingName = settingNames[sn];
      if (settingName.length <= 40 && (RE_SETTINGS_EXACT.test(settingName) || RE_SETTINGS_WORD.test(settingName))) {
        try { btn.click(); } catch (e) { return result('waiting', null, 'settings-click-failed'); }
        return result('clicked-settings', null, 'entry');
      }
    }
  }

  return result('waiting', null, sawDialog ? 'dialog-no-usage-entry' : 'no-settings-entry');
})();
""";
}
