using System.Text.Json;

namespace MuseLauncher.Core.Orchestration;

/// <summary>
/// Muse 页面「输入框」桥：找聊天输入区、写入任务文本、提交、快照当前状态。
/// 设计要点：
/// - 注入点在本应用自己的 WebView2 里，所以对页面而言这就是「本会话用户输入」，
///   跨账号派单不需要任何服务端权限
/// - 写入用 execCommand/原生 setter + InputEvent，兼容 React 受控组件
/// - 提交优先点发送按钮，找不到再派发 Enter 键序列
/// - 快照返回最近一条助手消息全文，供上层解析 [PMO-RESULT]
/// 占位符：__TEXT_JSON__ 注入前替换为 JSON 字符串字面量（含引号）。
/// </summary>
public static class ComposerScript
{
    public const string ScriptVersion = "1.0-pmo";
    public const int MaxAssistantChars = 12000;
    public const int MaxTailChars = 8000;

    private const string SharedCore = """
(function () {
  'use strict';
  var VERSION = '1.0-pmo';
  function norm(s) { return (s || '').replace(/\s+/g, ' ').trim(); }
  function text(el) {
    if (!el) return '';
    if (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') return (el.value || '');
    // 页面后台未渲染时 innerText 为空，只看它会误判「没写进去/已清空」。
    var a = el.innerText || '', b = el.textContent || '';
    return a.length >= b.length ? a : b;
  }
  function isVisible(el) {
    if (!el || !el.getClientRects) return false;
    var r = el.getBoundingClientRect();
    if (!(r.width > 0 && r.height > 0)) return false;
    var cs = null;
    try { cs = window.getComputedStyle(el); } catch (e) { cs = null; }
    if (!cs) return true;
    return cs.display !== 'none' && cs.visibility !== 'hidden' &&
      cs.opacity !== '0' && cs.pointerEvents !== 'none';
  }
  var RE_SEARCH_HINT = /(search|搜索|查找|filter|筛选)/i;
  function hintOf(el) {
    return [el.getAttribute && el.getAttribute('placeholder'),
      el.getAttribute && el.getAttribute('aria-label'),
      el.getAttribute && el.getAttribute('data-placeholder'),
      el.getAttribute && el.getAttribute('type'),
      el.name, el.id, (typeof el.className === 'string' ? el.className : '')]
      .filter(function (v) { return !!v; }).join(' ');
  }
  function composerCandidates() {
    var nodes = document.querySelectorAll(
      'textarea,[contenteditable],[role="textbox"],div[aria-label*="message" i],div[aria-label*="消息"]');
    // 第一遍：可见且尺寸正常（窗口在前台时的常规路径）。
    // 第二遍兜底：账号窗口未被选中/页面在后台时 WebView2 不渲染，
    // getBoundingClientRect 全为 0、isVisible 恒假，输入框明明在 DOM 里却找不到
    // （v1.3.4 自动切页超时根源）。此时忽略可见性与尺寸，只排除搜索框/只读/禁用。
    for (var pass = 0; pass < 2; pass++) {
      var out = [];
      for (var i = 0; i < nodes.length; i++) {
        var el = nodes[i];
        if (el.getAttribute('contenteditable') === 'false') continue;
        if (RE_SEARCH_HINT.test(hintOf(el))) continue;
        if (el.getAttribute('readonly') === 'true' || el.getAttribute('aria-readonly') === 'true') continue;
        if (el.disabled) continue;
        if (pass === 0) {
          if (!isVisible(el)) continue;
          var r = el.getBoundingClientRect();
          if (r.width < 100 || r.height < 14) continue;
        }
        out.push(el);
      }
      if (out.length) return out;
    }
    return [];
  }
  function findComposer() {
    var list = composerCandidates();
    if (!list.length) return null;
    list.sort(function (a, b) { return a.getBoundingClientRect().top - b.getBoundingClientRect().top; });
    return list[list.length - 1];
  }
  function labelOf(el) {
    return [el.getAttribute && el.getAttribute('aria-label'),
      el.getAttribute && el.getAttribute('title'),
      el.getAttribute && el.getAttribute('data-testid'),
      norm(el.textContent)].filter(function (v) { return !!v; }).join(' ');
  }
  var RE_STOP = /(停止|中断|stop|cancel\s*generation|abort)/i;
  // 样式上未被隐藏（不看尺寸）：窗口未选中/页面后台时 rect 全为 0，
  // isVisible 恒假，但 display/visibility 仍能区分「真隐藏」与「未渲染」。
  function styleShown(el) {
    var cs = null;
    try { cs = window.getComputedStyle(el); } catch (e) { cs = null; }
    if (!cs) return true;
    return cs.display !== 'none' && cs.visibility !== 'hidden' && cs.opacity !== '0';
  }
  function hasStopButton() {
    var btns = document.querySelectorAll('button,[role="button"],[data-testid*="stop"]');
    for (var pass = 0; pass < 2; pass++) {
      for (var i = 0; i < btns.length; i++) {
        if (pass === 0 ? !isVisible(btns[i]) : !styleShown(btns[i])) continue;
        if (RE_STOP.test(labelOf(btns[i]))) return true;
      }
    }
    return false;
  }
  var RE_ALLOW = /(允许|批准|同意|授权|allow|approve|permit|grant)/i;
  var RE_DENY = /(拒绝|不允许|取消|reject|deny|cancel|never\s+allow|don'?t\s+allow)/i;
  function approvalVisible() {
    var scopes = document.querySelectorAll('[role="dialog"],[role="alertdialog"],[class*="approval"],[class*="permission"],[class*="confirm"]');
    for (var s = 0; s < scopes.length; s++) {
      if (!styleShown(scopes[s])) continue;
      var btns = scopes[s].querySelectorAll('button,[role="button"]');
      for (var i = 0; i < btns.length; i++) {
        if (!styleShown(btns[i])) continue;
        var label = labelOf(btns[i]);
        if (RE_ALLOW.test(label) && !RE_DENY.test(label)) return true;
      }
    }
    return false;
  }
  var ASSISTANT_SELECTORS = ['[data-message-author-role="assistant"]', '[data-author="assistant"]',
    '[data-testid*="assistant"]', '[class*="assistant"]'];
  function lastAssistant() {
    for (var s = 0; s < ASSISTANT_SELECTORS.length; s++) {
      var nodes = document.querySelectorAll(ASSISTANT_SELECTORS[s]);
      for (var i = nodes.length - 1; i >= 0; i--) {
        var el = nodes[i];
        if (!styleShown(el)) continue;
        try { if (el.closest && el.closest('[contenteditable="true"]')) continue; } catch (e) {}
        var t = (el.innerText || el.textContent || '').trim();
        if (t.length < 2) continue;
        return { text: t, source: ASSISTANT_SELECTORS[s] };
      }
    }
    return { text: '', source: '' };
  }
  function tailText() {
    var main = document.querySelector('main') || document.body;
    if (!main) return '';
    var t = (main.innerText || '').trim();
    if (t.length < 20) t = (main.textContent || '').trim();
    return t.length > __MAX_TAIL__ ? t.slice(-__MAX_TAIL__) : t;
  }
  return {
    version: VERSION,
    findComposer: findComposer,
    text: text,
    isVisible: isVisible,
    styleShown: styleShown,
    hasStopButton: hasStopButton,
    approvalVisible: approvalVisible,
    lastAssistant: lastAssistant,
    tailText: tailText
  };
})();
""";

    private const string SnapshotTemplate = """
(function () {
  'use strict';
  var core = __CORE__;
  var composer = core.findComposer();
  var assistant = core.lastAssistant();
  var maxA = __MAX_ASSISTANT__;
  var text = assistant.text || '';
  if (text.length > maxA) text = text.slice(-maxA);
  var payload = {
    ok: true,
    version: core.version,
    url: (window.location ? window.location.href : ''),
    title: (document.title || ''),
    ready: (document.readyState || ''),
    busy: core.hasStopButton(),
    approval: core.approvalVisible(),
    composerFound: !!composer,
    composerEmpty: composer ? core.text(composer).trim().length === 0 : true,
    composerChars: composer ? core.text(composer).length : 0,
    assistantSource: assistant.source || '',
    assistantText: text,
    tail: core.tailText()
  };
  return JSON.stringify(payload);
})();
""";

    // 注意：WebView2 ExecuteScriptAsync 不等待 Promise，async 脚本直接 return 会拿到 "{}"。
    // 注入结果改存 window.__pmoInjectResult，由宿主轮询 BuildInjectPollScript 取回。
    private const string InjectTemplate = """
(function () {
  window.__pmoInjectResult = '';
  (async function () {
    try {
    'use strict';
    var core = __CORE__;
    var taskText = __TEXT_JSON__;
    function sleep(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }
    function fire(el, type, init) {
      try { el.dispatchEvent(new Event(type, init || { bubbles: true })); } catch (e) {}
    }
    function clearComposer(el) {
      el.focus();
      if (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') {
        var proto = el.tagName === 'TEXTAREA' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype;
        var desc = Object.getOwnPropertyDescriptor(proto, 'value');
        if (desc && desc.set) desc.set.call(el, ''); else el.value = '';
        fire(el, 'input');
        fire(el, 'change');
        return;
      }
      var sel = window.getSelection();
      var range = document.createRange();
      range.selectNodeContents(el);
      sel.removeAllRanges();
      sel.addRange(range);
      try { document.execCommand('delete', false, null); } catch (e) {}
      try { document.execCommand('selectAll', false, null); document.execCommand('delete', false, null); } catch (e) {}
      if ((el.innerText || '').trim().length) { el.textContent = ''; fire(el, 'input'); }
    }
    function writeText(el, value) {
      if (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') {
        var proto = el.tagName === 'TEXTAREA' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype;
        var desc = Object.getOwnPropertyDescriptor(proto, 'value');
        if (desc && desc.set) desc.set.call(el, value); else el.value = value;
        fire(el, 'input');
        fire(el, 'change');
        return;
      }
      el.focus();
      var sel = window.getSelection();
      var range = document.createRange();
      range.selectNodeContents(el);
      range.collapse(false);
      sel.removeAllRanges();
      sel.addRange(range);
      var inserted = false;
      try { inserted = document.execCommand('insertText', false, value); } catch (e) { inserted = false; }
      if (!inserted || (el.innerText || '').trim().length === 0) {
        el.textContent = value;
        try {
          el.dispatchEvent(new InputEvent('input', { bubbles: true, cancelable: true, data: value, inputType: 'insertText' }));
        } catch (e) { fire(el, 'input'); }
        fire(el, 'change');
      }
    }
    var RE_SEND = /(发送|提交|发出|send|submit)/i;
    var RE_NOT_SEND = /(停止|中断|stop|取消|cancel|附件|attach|上传|upload|语音|voice|mic)/i;
    function sendLabel(b) {
      return [b.getAttribute('aria-label'), b.getAttribute('title'),
        b.getAttribute('data-testid'), (b.textContent || '').trim()].filter(function (v) { return !!v; }).join(' ');
    }
    function btnDisabled(b) {
      return !!b.disabled || /true/i.test(b.getAttribute('aria-disabled') || '');
    }
    // 两遍找发送按钮：第一遍可见（前台常规路径），第二遍忽略尺寸只看样式未隐藏。
    // v1.3.5 根源：窗口未打开/页面后台时 rect 全为 0，第一遍恒找不到按钮，
    // 退化为合成 Enter 事件（isTrusted=false），React 输入框不认，inject-not-submitted。
    function findSendButton() {
      var composer = core.findComposer();
      if (!composer) return null;
      for (var pass = 0; pass < 2; pass++) {
        var scope = composer;
        for (var d = 0; d < 6 && scope && scope.parentElement; d++) {
          scope = scope.parentElement;
          var btns = scope.querySelectorAll('button,[role="button"],input[type="submit"]');
          for (var i = 0; i < btns.length; i++) {
            var b = btns[i];
            if (pass === 0 ? !core.isVisible(b) : !core.styleShown(b)) continue;
            var label = sendLabel(b);
            if (RE_SEND.test(label) && !RE_NOT_SEND.test(label) && !btnDisabled(b)) return b;
          }
        }
      }
      return null;
    }
    function clickButton(b) {
      try { b.focus(); } catch (e) {}
      var types = ['pointerdown', 'mousedown', 'pointerup', 'mouseup'];
      for (var i = 0; i < types.length; i++) {
        try {
          b.dispatchEvent(new MouseEvent(types[i], { bubbles: true, cancelable: true, view: window }));
        } catch (e) {}
      }
      try { b.click(); return true; } catch (e) { return false; }
    }
    function pressEnter(el) {
      try { el.focus(); } catch (e) {}
      var opts = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true };
      try { el.dispatchEvent(new KeyboardEvent('keydown', opts)); } catch (e) {}
      try {
        el.dispatchEvent(new InputEvent('beforeinput',
          { bubbles: true, cancelable: true, inputType: 'insertParagraph', data: null }));
      } catch (e) {}
      try { el.dispatchEvent(new KeyboardEvent('keypress', opts)); } catch (e) {}
      try { el.dispatchEvent(new KeyboardEvent('keyup', opts)); } catch (e) {}
    }
    function submitForm(el) {
      var form = el.closest ? el.closest('form') : null;
      if (!form) return false;
      try {
        if (form.requestSubmit) { form.requestSubmit(); return true; }
      } catch (e) {}
      try { form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })); return true; }
      catch (e) { return false; }
    }
    function isSubmitted(el) {
      return core.text(el).trim().length === 0 || core.hasStopButton();
    }
    async function waitSubmitted(el, ms) {
      var waited = 0;
      while (waited < ms) {
        if (isSubmitted(el)) return true;
        await sleep(200);
        waited += 200;
      }
      return isSubmitted(el);
    }
    var composer = core.findComposer();
    if (!composer) { window.__pmoInjectResult = JSON.stringify({ ok: false, reason: 'composer-not-found' }); return; }
    composer.scrollIntoView({ block: 'nearest' });
    clearComposer(composer);
    await sleep(80);
    writeText(composer, taskText);
    await sleep(150);
    var written = core.text(composer).length;
    if (written < 8) { window.__pmoInjectResult = JSON.stringify({ ok: false, reason: 'write-failed', written: written }); return; }
    // 多重提交兜底，每步后轮询确认（输入框清空或出现停止按钮）再决定是否下一步。
    // 顺序：发送按钮完整点击序列 → 表单 submit → Enter/beforeinput → 按钮重试。
    var submitVia = '';
    var attempts = [];
    var btn = findSendButton();
    if (btn) {
      attempts.push('button');
      if (clickButton(btn) && await waitSubmitted(composer, 1500)) submitVia = 'button';
    }
    if (!submitVia && submitForm(composer)) {
      attempts.push('form');
      if (await waitSubmitted(composer, 1200)) submitVia = 'form';
    }
    if (!submitVia) {
      attempts.push('enter');
      pressEnter(composer);
      if (await waitSubmitted(composer, 1200)) submitVia = 'enter';
    }
    if (!submitVia) {
      // 按钮可能因 React 状态未同步而迟迟才启用：补发 input 事件后重找再点。
      try {
        composer.dispatchEvent(new InputEvent('input',
          { bubbles: true, cancelable: true, data: null, inputType: 'insertText' }));
      } catch (e) { fire(composer, 'input'); }
      await sleep(400);
      btn = findSendButton();
      if (btn) {
        attempts.push('button-retry');
        if (clickButton(btn) && await waitSubmitted(composer, 1500)) submitVia = 'button-retry';
      }
    }
    var left = core.text(composer).trim().length;
    var busy = core.hasStopButton();
    window.__pmoInjectResult = JSON.stringify({
      ok: true,
      reason: '',
      written: written,
      viaButton: submitVia.indexOf('button') === 0,
      submitVia: submitVia,
      attempts: attempts.join(','),
      composerLeft: left,
      busy: busy,
      submitted: !!submitVia || left === 0 || busy
    });
    } catch (e) {
      window.__pmoInjectResult = JSON.stringify({ ok: false, reason: 'js-error:' + (e && e.message ? e.message : String(e)) });
    }
  })();
  return 'started';
})();
""";

    private const string StopTemplate = """
(function () {
  'use strict';
  var core = __CORE__;
  var btns = document.querySelectorAll('button,[role="button"],[data-testid*="stop"]');
  var RE_STOP = /(停止|中断|stop|cancel\s*generation|abort)/i;
  for (var i = 0; i < btns.length; i++) {
    var b = btns[i];
    if (!core.styleShown(b)) continue;
    var label = [b.getAttribute('aria-label'), b.getAttribute('title'),
      b.getAttribute('data-testid'), (b.textContent || '').trim()].filter(function (v) { return !!v; }).join(' ');
    if (RE_STOP.test(label)) { try { b.click(); return 'stopped'; } catch (e) { return 'failed'; } }
  }
  return 'not-busy';
})();
""";

    private static readonly JsonSerializerOptions JavaScriptFriendly = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BuildSnapshotScript()
    {
        var core = SharedCore
            .Replace("__MAX_TAIL__", MaxTailChars.ToString());
        return SnapshotTemplate
            .Replace("__CORE__", core)
            .Replace("__MAX_ASSISTANT__", MaxAssistantChars.ToString());
    }

    public static string BuildInjectScript(string taskText)
    {
        var core = SharedCore.Replace("__MAX_TAIL__", MaxTailChars.ToString());
        return InjectTemplate
            .Replace("__CORE__", core)
            .Replace("__TEXT_JSON__", JsonSerializer.Serialize(taskText ?? "", JavaScriptFriendly));
    }

    /// <summary>轮询注入结果：未完成返回空字符串，完成返回结果 JSON。</summary>
    public static string BuildInjectPollScript()
        => "(function () { return window.__pmoInjectResult || ''; })();";

    public static string BuildStopScript()
    {
        var core = SharedCore.Replace("__MAX_TAIL__", MaxTailChars.ToString());
        return StopTemplate.Replace("__CORE__", core);
    }

    /// <summary>页面快照。</summary>
    public sealed record ComposerSnapshot(
        bool Ok,
        string Url,
        string Title,
        bool Busy,
        bool ApprovalVisible,
        bool ComposerFound,
        bool ComposerEmpty,
        int ComposerChars,
        string AssistantSource,
        string AssistantText,
        string Tail);

    public static bool TryParseSnapshot(string? rawScriptResult, out ComposerSnapshot snapshot)
    {
        snapshot = new ComposerSnapshot(false, "", "", false, false, false, true, 0, "", "", "");
        var json = UnwrapScriptString(rawScriptResult);
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            snapshot = new ComposerSnapshot(
                Ok: ReadBool(root, "ok"),
                Url: ReadString(root, "url"),
                Title: ReadString(root, "title"),
                Busy: ReadBool(root, "busy"),
                ApprovalVisible: ReadBool(root, "approval"),
                ComposerFound: ReadBool(root, "composerFound"),
                ComposerEmpty: ReadBool(root, "composerEmpty"),
                ComposerChars: ReadInt(root, "composerChars"),
                AssistantSource: ReadString(root, "assistantSource"),
                AssistantText: ReadString(root, "assistantText"),
                Tail: ReadString(root, "tail"));
            return true;
        }
        catch (JsonException) { return false; }
    }

    public sealed record InjectResult(bool Ok, string Reason, bool Submitted, bool ViaButton, int Written, int ComposerLeft,
        string SubmitVia = "", string Attempts = "");

    public static bool TryParseInjectResult(string? rawScriptResult, out InjectResult result)
    {
        result = new InjectResult(false, "unparsable", false, false, 0, 0);
        var json = UnwrapScriptString(rawScriptResult);
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("ok", out _))
            {
                result = new InjectResult(false,
                    "unparsable:" + (json.Length > 120 ? json[..120] : json), false, false, 0, 0);
                return true;
            }
            var reason = ReadString(root, "reason");
            result = new InjectResult(
                Ok: ReadBool(root, "ok"),
                Reason: reason.Length > 0 ? reason : (ReadBool(root, "ok") ? "" : "unknown"),
                Submitted: ReadBool(root, "submitted"),
                ViaButton: ReadBool(root, "viaButton"),
                Written: ReadInt(root, "written"),
                ComposerLeft: ReadInt(root, "composerLeft"),
                SubmitVia: ReadString(root, "submitVia"),
                Attempts: ReadString(root, "attempts"));
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>WebView2 会把脚本字符串结果再包一层 JSON 引号，这里剥壳。</summary>
    public static string UnwrapScriptString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null") return "";
        var value = raw.Trim();
        if (!value.StartsWith('"')) return value;
        try
        {
            var unwrapped = JsonSerializer.Deserialize<string>(value);
            if (unwrapped != null) return unwrapped;
        }
        catch (JsonException) { }
        return value;
    }

    private static string ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString() ?? "" : "";

    private static bool ReadBool(JsonElement root, string name)
        => root.TryGetProperty(name, out var node) && node.ValueKind is JsonValueKind.True or JsonValueKind.False
            && node.GetBoolean();

    private static int ReadInt(JsonElement root, string name)
        => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Number
            && node.TryGetInt32(out var value) ? value : 0;
}