namespace MuseLauncher.Core;

/// <summary>
/// 聊天背景图的页面侧配合脚本（镜像安卓 BackgroundHelper）。
/// WebView2 控件底色设为透明后，还需要页面根元素背景透明，控件下方的背景图才能透出来；
/// 页面自带的卡片/气泡仍有各自底色，配合宿主侧的主题色半透明遮罩保证文字可读性。
/// </summary>
public static class BackgroundHelper
{
    /// <summary>注入的样式元素 id，移除时按此定位</summary>
    public const string StyleElementId = "muse-launcher-bg-style";

    /// <summary>遮罩不透明度（0-1）：背景图之上、WebView 之下压一层主题底色，图片只淡淡透出</summary>
    public const double ScrimOpacity = 0.80;

    /// <summary>按开关生成同步脚本：开 = 装上透明背景样式（幂等），关 = 摘掉样式恢复页面自带底色。</summary>
    public static string BuildSyncScript(bool enabled)
    {
        return enabled
            ? "(function(){try{"
              + "var id='" + StyleElementId + "';"
              + "var el=document.getElementById(id);"
              + "if(!el){el=document.createElement('style');el.id=id;"
              + "(document.head||document.documentElement).appendChild(el);}"
              + "el.textContent='html,body{background:transparent !important;}';"
              + "}catch(e){}})();"
            : "(function(){try{"
              + "var el=document.getElementById('" + StyleElementId + "');"
              + "if(el&&el.parentNode)el.parentNode.removeChild(el);"
              + "}catch(e){}})();";
    }
}
