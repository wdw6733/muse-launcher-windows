using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>用量探针一步的结果：等待页面就绪 / 已点开设置 / 已点开用量 / 已拿到用量文案。</summary>
public enum UsageProbeState { Unknown, Waiting, ClickedSettings, ClickedUsage, Ready }

public sealed record UsageProbeStep(UsageProbeState State, string? Text);

/// <summary>
/// muse.ai「设置 → 用量」页读取探针（启发式，与 muse2api 浏览器驱动同一路线）：
/// 在该账号自己的浏览器会话里（隐藏 WebView2，与可见页同环境/同代理/同 Cookie）打开 muse.ai，
/// 逐步点开设置与用量页，命中带百分比与额度标签的容器后回传其 innerText，C# 侧用 UsageQuota 解析。
/// 每跑一步返回一个状态，宿主轮询推进；全程不触碰用户可见的标签页。
/// DOM 结构无法在未登录实机上验证：选择器与文案模式集中在本类，页面改版时只改这里。
/// </summary>
public static class UsageQuotaProbe
{
    public const string ScriptVersion = "1.0-launcher";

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
            if (state == UsageProbeState.Ready && string.IsNullOrWhiteSpace(text)) return false;
            step = new UsageProbeStep(state, text);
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

  var RE_USAGE_LABEL = /^(用量|使用量|使用情况|用量与限额|usage)$/i;
  var RE_SETTINGS_LABEL = /(设置|偏好设置|個人設定|个人设置|settings|preferences)/i;
  var RE_WEEKLY = /(weekly|每周|每週)/i;
  var RE_TOPUP = /(additional tokens|extra tokens|top-?up|额外|附加|加购)/i;
  var RE_PCT = /\d{1,3}(\.\d+)?\s*%/;
  var MAX_TEXT = 20000;

  function norm(s) { return (s || '').replace(/\s+/g, ' ').trim(); }

  function textOf(el) {
    if (!el) return '';
    if (el.tagName === 'INPUT') return norm(el.value);
    return norm(el.innerText || el.textContent || el.getAttribute('aria-label') || '');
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

  function result(state, text) {
    var payload = { v: 1, state: state };
    if (typeof text === 'string') payload.text = text.slice(0, MAX_TEXT);
    return JSON.stringify(payload);
  }

  // 1) 用量内容已经渲染出来：优先取包含它的对话框，其次设置页主体，最后退回整页文本。
  var dialogs = document.querySelectorAll('[role="dialog"],[role="alertdialog"]');
  for (var i = 0; i < dialogs.length; i++) {
    if (!isVisible(dialogs[i])) continue;
    var dt = dialogs[i].innerText || '';
    if (RE_PCT.test(dt) && (RE_WEEKLY.test(dt) || RE_TOPUP.test(dt))) return result('ready', dt);
  }
  var bodyText = (document.body && document.body.innerText) || '';
  if (RE_PCT.test(bodyText) && (RE_WEEKLY.test(bodyText) || RE_TOPUP.test(bodyText))
      && /(settings|设置|設定)/i.test(document.title + ' ' + location.pathname)) {
    return result('ready', bodyText);
  }

  // 2) 「用量」导航项已出现（设置菜单/对话框打开后）：点它。
  var clickables = document.querySelectorAll('button,a,[role="button"],[role="menuitem"],[role="tab"],li');
  for (var u = 0; u < clickables.length; u++) {
    var item = clickables[u];
    if (!isVisible(item)) continue;
    var label = textOf(item);
    if (label && label.length <= 24 && RE_USAGE_LABEL.test(label)) {
      try { item.click(); } catch (e) { return result('waiting'); }
      return result('clicked-usage');
    }
  }

  // 3) 还没打开设置：找设置入口（齿轮按钮的 aria-label/title 或短文案）点开。
  for (var s = 0; s < clickables.length; s++) {
    var btn = clickables[s];
    if (!isVisible(btn)) continue;
    var name = norm(btn.getAttribute('aria-label') || btn.getAttribute('title') || textOf(btn));
    if (name && name.length <= 24 && RE_SETTINGS_LABEL.test(name)) {
      try { btn.click(); } catch (e) { return result('waiting'); }
      return result('clicked-settings');
    }
  }

  return result('waiting');
})();
""";
}
