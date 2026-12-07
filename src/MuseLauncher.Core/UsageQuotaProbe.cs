using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>用量探针一步的结果：等待 / 已点菜单入口 / 已点设置项 / 已拿到用量文案。</summary>
public enum UsageProbeState { Unknown, Waiting, ClickedMenu, ClickedSettings, Ready }

public sealed record UsageProbeStep(UsageProbeState State, string? Text, string? Detail = null);

/// <summary>
/// muse.ai 用量读取探针，按 muse2api 实测路线推进：
/// [data-testid="hatch-dock-more"] 菜单入口 → [role=menuitem] 中的 Settings/設定/设置
/// → 可见 [role=dialog]/[aria-modal=true] 的 innerText。少量兜底为 aria-label 精确设置入口、
/// [role=menu] 内精确设置文案与 Ctrl/Cmd+, 快捷键。点击用带坐标的 pointer/mouse 事件序列，
/// 接近真实鼠标点击；全程在该账号隐藏 WebView2 会话内，不触碰用户可见页。
/// </summary>
public static class UsageQuotaProbe
{
    public const string ScriptVersion = "1.3-launcher";

    /// <summary>宿主轮询间隔（毫秒）与最长等待（毫秒）：SPA 打开菜单/对话框都是异步渲染。</summary>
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
                "clicked-menu" => UsageProbeState.ClickedMenu,
                "clicked-settings" => UsageProbeState.ClickedSettings,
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

  var SETTINGS_TEXTS = ['Settings', '設定', '设置'];
  var RE_USAGE_SECTION = /^(Usage|用量|使用量|使用情况|使用情況)$/m;
  var RE_USED_PCT = /(\d{1,3}(\.\d+)?\s*%\s*(used|已使用|已用)|(used|已使用|已用)\s*\d{1,3}(\.\d+)?\s*%)/i;
  var RE_QUOTA_CONTEXT = /(weekly|additional tokens|extra tokens|free plan|power plan|maximum plan|每周|每週|额外|額外|免费计划|免費計劃|重置|resets)/i;
  function hasQuotaText(text) {
    return RE_USED_PCT.test(text) && (RE_USAGE_SECTION.test(text) || RE_QUOTA_CONTEXT.test(text));
  }
  var MAX_TEXT = 20000;

  var probe = window.__museUsageProbe;
  if (!probe) {
    probe = window.__museUsageProbe = {
      step: 0, menuClicks: 0, settingsClicks: 0, shortcuts: 0, dialogScrolls: 0,
      lastMenuStep: -99, lastSettingsStep: -99, lastShortcutStep: -99
    };
  }
  probe.step += 1;

  function norm(s) { return (s || '').replace(/\s+/g, ' ').trim(); }

  function isSettingsText(s) {
    var text = norm(s);
    for (var i = 0; i < SETTINGS_TEXTS.length; i++) {
      if (text === SETTINGS_TEXTS[i]) return true;
    }
    return false;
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

  function canAttempt(count, max, lastStep, cooldown) {
    return count < max && probe.step - lastStep >= cooldown;
  }

  // Radix 菜单对裸 element.click() 可能无反应：派发带中心坐标的完整指针序列。
  function dispatchPointerClick(el) {
    var r = el.getBoundingClientRect();
    var x = r.left + r.width / 2;
    var y = r.top + r.height / 2;
    var types = ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click'];
    for (var i = 0; i < types.length; i++) {
      var type = types[i];
      var down = type === 'pointerdown' || type === 'mousedown';
      var init = {
        bubbles: true, cancelable: true, composed: true, view: window,
        clientX: x, clientY: y,
        screenX: (window.screenX || 0) + x, screenY: (window.screenY || 0) + y,
        button: 0, buttons: down ? 1 : 0,
        pointerId: 1, pointerType: 'mouse', isPrimary: true
      };
      var event;
      if (type.indexOf('pointer') === 0 && typeof PointerEvent === 'function') {
        event = new PointerEvent(type, init);
      } else {
        event = new MouseEvent(type, init);
      }
      el.dispatchEvent(event);
      if (type === 'mousedown' && el.focus) {
        try { el.focus({ preventScroll: true }); } catch (e) { try { el.focus(); } catch (ignored) {} }
      }
    }
  }

  function clickElement(el) {
    try {
      dispatchPointerClick(el);
      return true;
    } catch (e) {
      try { el.click(); return true; } catch (ignored) { return false; }
    }
  }

  // 1) 对话框已打开：读可见 dialog/aria-modal 文本。innerText 可能漏掉折叠线以下的
  //    Usage 区（content-visibility/滚动容器），textContent 兜底；仍没有就点 General
  //    并滚动对话框内的可滚动容器，下一轮再读。
  var rawDialogs = document.querySelectorAll('[role="dialog"],[aria-modal="true"]');
  var sawDialog = false;
  for (var d = 0; d < rawDialogs.length; d++) {
    var dialog = rawDialogs[d];
    if (!isVisible(dialog)) continue;
    var nested = false;
    for (var nd = 0; nd < rawDialogs.length; nd++) {
      if (nd !== d && isVisible(rawDialogs[nd]) && rawDialogs[nd].contains(dialog)) nested = true;
    }
    if (nested) continue;
    sawDialog = true;
    var dialogText = dialog.innerText || '';
    if (hasQuotaText(dialogText)) {
      return result('ready', dialogText, 'dialog');
    }
    var textParts = [];
    var walker = document.createTreeWalker(dialog, NodeFilter.SHOW_TEXT);
    var textNode;
    while ((textNode = walker.nextNode())) {
      var part = norm(textNode.nodeValue);
      if (part) textParts.push(part);
    }
    var dialogAllText = textParts.join('\n');
    if (hasQuotaText(dialogAllText)) {
      return result('ready', dialogAllText, 'dialog-textcontent');
    }
    probe.dialogFlags = 'len=' + dialogAllText.length
      + ' usage=' + (RE_USAGE_SECTION.test(dialogAllText) ? 1 : 0)
      + ' used=' + (RE_USED_PCT.test(dialogAllText) ? 1 : 0)
      + ' ctx=' + (RE_QUOTA_CONTEXT.test(dialogAllText) ? 1 : 0);
    if (probe.dialogScrolls < 6) {
      probe.dialogScrolls += 1;
      var generalTexts = ['General', '通用', '一般'];
      var navItems = dialog.querySelectorAll('button,[role="button"],[role="tab"],li,a');
      for (var g = 0; g < navItems.length; g++) {
        if (isVisible(navItems[g]) && generalTexts.indexOf(norm(navItems[g].textContent)) >= 0) {
          clickElement(navItems[g]);
          break;
        }
      }
      var scrollers = [dialog].concat([].slice.call(dialog.querySelectorAll('*')));
      var scrolled = false;
      for (var sc = 0; sc < scrollers.length; sc++) {
        var el = scrollers[sc];
        if (el.scrollHeight > el.clientHeight + 40 && el.clientHeight > 0) {
          el.scrollTop = Math.min(el.scrollHeight, el.scrollTop + el.clientHeight);
          scrolled = true;
        }
      }
      return result('waiting', null, scrolled ? 'dialog-scrolled' : 'dialog-general');
    }
  }
  if (sawDialog) return result('waiting', null,
    'dialog-no-usage-content ' + (probe.dialogFlags || 'len=0'));

  // 2) 菜单已打开：在 menuitem 中找精确 Settings/設定/设置（自身或子 span/div，
  //    菜单项可能带 Ctrl+, 后缀）；兜底 [role=menu] 内 button/span/div 精确文案。
  var settingsTarget = null;
  var settingsDetail = 'menuitem';
  var menuItems = document.querySelectorAll('[role="menuitem"]');
  for (var i = 0; i < menuItems.length && !settingsTarget; i++) {
    var item = menuItems[i];
    if (!isVisible(item)) continue;
    if (isSettingsText(item.textContent)) {
      settingsTarget = item;
      break;
    }
    var children = item.querySelectorAll('span,div');
    for (var c = 0; c < children.length; c++) {
      if (isSettingsText(children[c].textContent)) {
        settingsTarget = item;
        break;
      }
    }
  }
  if (!settingsTarget) {
    var menuFallbacks = document.querySelectorAll('[role="menu"] button,[role="menu"] span,[role="menu"] div');
    var fallbackCandidates = [];
    for (var f = 0; f < menuFallbacks.length; f++) {
      var fallback = menuFallbacks[f];
      if (isVisible(fallback) && isSettingsText(fallback.textContent)) {
        var fr = fallback.getBoundingClientRect();
        fallbackCandidates.push({ el: fallback, area: fr.width * fr.height });
      }
    }
    fallbackCandidates.sort(function (a, b) { return a.area - b.area; });
    if (fallbackCandidates.length) {
      settingsTarget = fallbackCandidates[0].el;
      settingsDetail = 'menu-fallback';
    }
  }
  if (settingsTarget) {
    if (!canAttempt(probe.settingsClicks, 2, probe.lastSettingsStep, 3)) {
      return result('waiting', null,
        probe.settingsClicks >= 2 ? 'settings-click-exhausted' : 'settings-click-cooldown');
    }
    probe.settingsClicks += 1;
    probe.lastSettingsStep = probe.step;
    if (!clickElement(settingsTarget)) return result('waiting', null, 'settings-click-failed');
    return result('clicked-settings', null, settingsDetail);
  }
  if (probe.menuClicks > 0 && probe.step - probe.lastMenuStep < 3) {
    return result('waiting', null, 'menu-no-settings-item');
  }

  // 3) 菜单入口：优先 hatch-dock-more，兜底 aria-label 精确 Settings/設定/设置。
  var entry = null;
  var entryDetail = 'hatch-dock-more';
  var dockMore = document.querySelectorAll('[data-testid="hatch-dock-more"]');
  for (var e = 0; e < dockMore.length; e++) {
    if (isVisible(dockMore[e])) { entry = dockMore[e]; break; }
  }
  if (!entry) {
    var ariaCandidates = document.querySelectorAll('button,[role="button"]');
    for (var a = 0; a < ariaCandidates.length; a++) {
      var candidate = ariaCandidates[a];
      if (isVisible(candidate) && isSettingsText(candidate.getAttribute('aria-label'))) {
        entry = candidate;
        entryDetail = 'aria-settings-entry';
        break;
      }
    }
  }
  if (entry && canAttempt(probe.menuClicks, 2, probe.lastMenuStep, 3)) {
    probe.menuClicks += 1;
    probe.lastMenuStep = probe.step;
    if (!clickElement(entry)) return result('waiting', null, 'menu-click-failed');
    return result('clicked-menu', null, entryDetail);
  }

  // 4) 快捷键兜底：先 Ctrl+,，隔几步再 Meta+,，避免同一步双发开关两次。
  if (probe.step >= 6 && probe.step - probe.lastMenuStep >= 3
      && canAttempt(probe.shortcuts, 2, probe.lastShortcutStep, 4)) {
    var useMeta = probe.shortcuts >= 1;
    probe.shortcuts += 1;
    probe.lastShortcutStep = probe.step;
    var target = document.activeElement || document.body || document;
    try {
      target.dispatchEvent(new KeyboardEvent('keydown', {
        key: ',', code: 'Comma', keyCode: 188, which: 188,
        ctrlKey: !useMeta, metaKey: useMeta, bubbles: true, cancelable: true
      }));
    } catch (err) {
      return result('waiting', null, 'shortcut-failed');
    }
    return result('waiting', null, useMeta ? 'shortcut-meta-comma' : 'shortcut-ctrl-comma');
  }

  return result('waiting', null, entry ? 'menu-no-settings-item' : 'no-menu-entry');
})();
""";
}
