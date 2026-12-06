using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>
/// 面板滚动救援（移植安卓 v1.5.19 真机验证版）：脚本契约——打标、手势守卫、
/// 手动驱动（滚轮为主力）三层的关键串必须在生成脚本里齐备且幂等；
/// Windows 端无 JS 桥，report 只镜像 __museScrollRescueLog，不得引用安卓的 MuseDownload。
/// </summary>
public class PanelScrollRescueTest
{
    [Fact]
    public void Script_IsIdempotentAndKeepsLogMirror()
    {
        var js = PanelScrollRescue.BuildRescueScript();
        Assert.Contains("if(window.__museScrollRescue)return;", js);
        Assert.Contains("window.__museScrollRescueLog=log;", js);
        Assert.DoesNotContain("MuseDownload", js);
    }

    [Fact]
    public void Script_MarksPanelsAndInstallsTouchActionStyle()
    {
        var js = PanelScrollRescue.BuildRescueScript();
        Assert.Contains(PanelScrollRescue.RescueClass, js);
        Assert.Contains(PanelScrollRescue.StyleElementId, js);
        Assert.Contains("touch-action:pan-y !important;", js);
        Assert.Contains("function findScroller(root)", js);
        Assert.Contains("function scan()", js);
        Assert.Contains("new MutationObserver(schedule)", js);
        // 弹层命中口径：fixed + 面积 ≥ 视口 40%
        Assert.Contains("st.position!=='fixed'", js);
        Assert.Contains("vw*vh*0.4", js);
    }

    [Fact]
    public void Script_GuardBlocksPropagationWithoutPreventDefault()
    {
        var js = PanelScrollRescue.BuildRescueScript();
        Assert.Contains("function findRescueScroller(target)", js);
        Assert.Contains("function canScrollY(el,dy)", js);
        Assert.Contains("document.addEventListener('touchmove',onMoveTouch,{capture:true,passive:false});", js);
        Assert.Contains("document.addEventListener('wheel',onWheelGuard,{capture:true,passive:false});", js);
        Assert.Contains("e.stopPropagation();e.stopImmediatePropagation();", js);
    }

    [Fact]
    public void Script_DriveLayerDrivesScrollTopFromTouchAndWheel()
    {
        var js = PanelScrollRescue.BuildRescueScript();
        // window 捕获层注册（传播路径最上游）
        Assert.Contains("window.addEventListener('touchmove',onDriveMove,{capture:true,passive:false});", js);
        Assert.Contains("window.addEventListener('wheel',onDriveWheel,{capture:true,passive:false});", js);
        // 8px 阈值、位移直驱、惯性衰减、滚轮 deltaMode 换算
        Assert.Contains("var DRIVE_PX=8;", js);
        Assert.Contains("function onDriveMove(e)", js);
        Assert.Contains("function onDriveWheel(e)", js);
        Assert.Contains("if(dm===1)dy*=16;else if(dm===2)dy*=sc.clientHeight;", js);
        Assert.Contains("function startFling(sc,v)", js);
        Assert.Contains("f.v*=0.95;", js);
        Assert.Contains("requestAnimationFrame(flingStep)", js);
    }
}
