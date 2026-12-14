using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IslandX;
using IslandX.Contracts;
using IslandX.Rendering;

namespace WeatherProbe;

/// <summary>
/// 灵动点模式（Dot mode）磁吸热区、离场滞后迟滞、防重触冷却、D3 放歌悬空纯声波与 STA 形态稳定自检套件。
/// </summary>
public static class DotHoverTests
{
    public static bool Run(string? shotDir = null)
    {
        Console.WriteLine("=== 灵动点模式悬停防抖与磁吸热区自检（DotHoverPolicy + STA IslandWindow）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        const double winWidth = 880.0;
        const double topMargin = 6.0;

        // ---- 1. 核心灵动点磁吸区：贴顶 y=0、无顶部浪费且尺寸宽裕（>=184×34）----
        var coreRect = DotHoverPolicy.ComputeCoreDotHitRect(winWidth);
        var topEdgeCenterHit = DotHoverPolicy.IsInsideCoreDotZone(new Point(440.0, 0.0), winWidth);
        var topEdgeLeftHit = DotHoverPolicy.IsInsideCoreDotZone(new Point(coreRect.Left, 0.0), winWidth);
        var topEdgeRightHit = DotHoverPolicy.IsInsideCoreDotZone(new Point(coreRect.Right, 0.0), winWidth);
        var coreBottomHit = DotHoverPolicy.IsInsideCoreDotZone(new Point(440.0, coreRect.Bottom), winWidth);
        var coreOutside = !DotHoverPolicy.IsInsideCoreDotZone(new Point(440.0, coreRect.Bottom + 0.5), winWidth)
            && !DotHoverPolicy.IsInsideCoreDotZone(new Point(440.0, -0.5), winWidth)
            && !DotHoverPolicy.IsInsideCoreDotZone(new Point(coreRect.Left - 0.5, 10.0), winWidth)
            && !DotHoverPolicy.IsInsideCoreDotZone(new Point(coreRect.Right + 0.5, 10.0), winWidth);

        Check("核心灵动点磁吸区顶缘锚定 y=0、宽度≥184×高度≥34 且边界精确",
            coreRect.Top == 0.0
            && coreRect.Width >= 184.0
            && coreRect.Height >= 34.0
            && Math.Abs((coreRect.Left + coreRect.Right) / 2.0 - (winWidth / 2.0)) < 0.001
            && topEdgeCenterHit && topEdgeLeftHit && topEdgeRightHit && coreBottomHit && coreOutside,
            $"rect={coreRect}, topHits=({topEdgeCenterHit},{topEdgeLeftHit},{topEdgeRightHit},{coreBottomHit}), out={coreOutside}");

        // ---- 2. HoverZone 尺寸随状态平滑外扩与收回 ----
        var restingHz = DotHoverPolicy.ComputeHoverZoneSize(68, 8, topMargin, dotHoverEngaged: false, winWidth);
        var morphEarlyHz = DotHoverPolicy.ComputeHoverZoneSize(100, 12, topMargin, dotHoverEngaged: true, winWidth);
        var pillHz = DotHoverPolicy.ComputeHoverZoneSize(300, 40, topMargin, dotHoverEngaged: true, winWidth);
        var twoLineHz = DotHoverPolicy.ComputeHoverZoneSize(340, 54, topMargin, dotHoverEngaged: true, winWidth);
        var collapsingHz = DotHoverPolicy.ComputeHoverZoneSize(300, 40, topMargin, dotHoverEngaged: false, winWidth);

        Check("HoverZone 尺寸待机维持核心磁吸区，悬停展开平滑外扩含迟滞边距，收回即刻收紧",
            restingHz.Width == DotHoverPolicy.CoreHitWidth && restingHz.Height == DotHoverPolicy.CoreHitHeight
            && morphEarlyHz.Width >= DotHoverPolicy.CoreHitWidth && morphEarlyHz.Height >= DotHoverPolicy.CoreHitHeight
            && Math.Abs(pillHz.Width - (300 + (DotHoverPolicy.LeavePadX * 2))) < 0.001
            && Math.Abs(pillHz.Height - (topMargin + 40 + DotHoverPolicy.LeavePadBottom)) < 0.001
            && Math.Abs(twoLineHz.Width - (340 + (DotHoverPolicy.LeavePadX * 2))) < 0.001
            && Math.Abs(twoLineHz.Height - (topMargin + 54 + DotHoverPolicy.LeavePadBottom)) < 0.001
            && collapsingHz == restingHz,
            $"rest={restingHz}, early={morphEarlyHz}, pill={pillHz}, 2line={twoLineHz}, collapse={collapsingHz}");

        // ---- 3. 膨胀离场边界（含左右 16px、底 14px、顶缘 y=0 与 Split 气泡扩展）----
        var padded = DotHoverPolicy.ComputePaddedHoverBounds(winWidth, topMargin, bodyWidth: 300, bodyHeight: 40);
        var inCenter = DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(440, 26), winWidth, topMargin, 300, 40);
        var inTopEdge = DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(440, 0), winWidth, topMargin, 300, 40);
        var inLeftPad = DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(290 - DotHoverPolicy.LeavePadX, 26), winWidth, topMargin, 300, 40);
        var inRightPad = DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(590 + DotHoverPolicy.LeavePadX, 26), winWidth, topMargin, 300, 40);
        var inBottomPad = DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(440, topMargin + 40 + DotHoverPolicy.LeavePadBottom), winWidth, topMargin, 300, 40);
        var outLeft = !DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(290 - DotHoverPolicy.LeavePadX - 0.5, 26), winWidth, topMargin, 300, 40);
        var outRight = !DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(590 + DotHoverPolicy.LeavePadX + 0.5, 26), winWidth, topMargin, 300, 40);
        var outBottom = !DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(440, topMargin + 40 + DotHoverPolicy.LeavePadBottom + 0.5), winWidth, topMargin, 300, 40);
        var outAbove = !DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(440, -1.0), winWidth, topMargin, 300, 40);
        var splitRightIn = DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(640, 26), winWidth, topMargin, 300, 40, rightExtra: 42);
        var splitRightOut = !DotHoverPolicy.IsInsidePaddedHoverBounds(new Point(649, 26), winWidth, topMargin, 300, 40, rightExtra: 42);

        Check("胶囊膨胀离场边界覆盖 y=0..60 与左右+16px/底+14px 缓冲及右侧 Split 扩展",
            padded.Top == 0.0
            && Math.Abs(padded.Left - 274.0) < 0.001
            && Math.Abs(padded.Right - 606.0) < 0.001
            && Math.Abs(padded.Bottom - 60.0) < 0.001
            && inCenter && inTopEdge && inLeftPad && inRightPad && inBottomPad
            && outLeft && outRight && outBottom && outAbove
            && splitRightIn && splitRightOut,
            $"padded={padded}, in=({inCenter},{inTopEdge},{inLeftPad},{inRightPad},{inBottomPad}), out=({outLeft},{outRight},{outBottom},{outAbove}), split=({splitRightIn},{splitRightOut})");

        // ---- 4. 主动收回防重触冷却判据 ----
        const long tCollapse = 10_000;
        var allowNoCollapse = DotHoverPolicy.ShouldAllowDotEnter(null, winWidth, tCollapse, null);
        var blockEdgeDuringCooldown = !DotHoverPolicy.ShouldAllowDotEnter(new Point(560, 25), winWidth, tCollapse + 50, tCollapse);
        var blockBelowDuringCooldown = !DotHoverPolicy.ShouldAllowDotEnter(new Point(440, 42), winWidth, tCollapse + 120, tCollapse);
        var blockNullDuringCooldown = !DotHoverPolicy.ShouldAllowDotEnter(null, winWidth, tCollapse + DotHoverPolicy.CollapseRetriggerCooldownMs - 1, tCollapse);
        var allowCoreSnapDuringCooldown = DotHoverPolicy.ShouldAllowDotEnter(new Point(440, 0), winWidth, tCollapse + 40, tCollapse)
            && DotHoverPolicy.ShouldAllowDotEnter(new Point(440, 12), winWidth, tCollapse + 40, tCollapse);
        var allowAfterCooldown = DotHoverPolicy.ShouldAllowDotEnter(new Point(560, 25), winWidth, tCollapse + DotHoverPolicy.CollapseRetriggerCooldownMs, tCollapse)
            && DotHoverPolicy.ShouldAllowDotEnter(null, winWidth, tCollapse + DotHoverPolicy.CollapseRetriggerCooldownMs, tCollapse);

        Check("收回冷却期内阻断外缘扫过重触，放行直入核心磁吸区及冷却到期后的正常触发",
            allowNoCollapse
            && blockEdgeDuringCooldown
            && blockBelowDuringCooldown
            && blockNullDuringCooldown
            && allowCoreSnapDuringCooldown
            && allowAfterCooldown,
            $"noCollapse={allowNoCollapse}, blockEdge={blockEdgeDuringCooldown}, blockBelow={blockBelowDuringCooldown}, blockNull={blockNullDuringCooldown}, coreSnap={allowCoreSnapDuringCooldown}, after={allowAfterCooldown}");

        // ---- 4b. D3 灵动点悬空纯声波：6->11 纺锤映射、深浅壁纸自适应对比取色与 120fps 平滑收敛 ----
        var mapped11 = new float[DotSpectrumVisualizer.BarCount];
        DotSpectrumVisualizer.MapBandsTo11([1.0f, 0.8f, 0.6f, 0.4f, 0.25f, 0.2f], mapped11);
        var mappedBad = new float[DotSpectrumVisualizer.BarCount];
        DotSpectrumVisualizer.MapBandsTo11([float.NaN, float.PositiveInfinity, -2.0f, 3.0f, 0.5f, 0.5f], mappedBad);
        var (onLight1, _) = DotSpectrumVisualizer.ResolvePalette(Color.FromRgb(0xFF, 0xD6, 0xE7), forDarkBackground: false);
        var (onDark1, _) = DotSpectrumVisualizer.ResolvePalette(Color.FromRgb(0x28, 0x35, 0x55), forDarkBackground: true);
        var lightBgLuma = (0.299 * onLight1.R + 0.587 * onLight1.G + 0.114 * onLight1.B) / 255.0;
        var darkBgLuma = (0.299 * onDark1.R + 0.587 * onDark1.G + 0.114 * onDark1.B) / 255.0;

        Check("D3 悬空纯声波：6→11 纺锤映射（中心低音最强、异常值安全钳位）且深浅壁纸对比亮度自动反转",
            mapped11[5] > mapped11[2] && mapped11[2] > mapped11[0]
            && mapped11[5] > 0.9f && mapped11[0] > 0.05f && mapped11[10] > 0.05f
            && mappedBad.All(v => float.IsFinite(v) && v >= 0.0f && v <= 1.0f)
            && lightBgLuma < 0.55 && darkBgLuma > 0.62,
            $"mid={mapped11[5]:F2}, wing={mapped11[2]:F2}, edge={mapped11[0]:F2}, lightBgLuma={lightBgLuma:F2}, darkBgLuma={darkBgLuma:F2}");

        // ---- 5. STA IslandWindow 完整交互状态机与零空闲 CPU 验证 ----
        string? staError = null;
        bool normalClickThroughOk = false;
        bool dotInitOk = false;
        bool hoverExpandOk = false;
        bool handoffAndGraceOk = false;
        bool paddedHoldOk = false;
        bool collapseAndAntiRetriggerOk = false;
        bool dotVisualizerOk = false;
        bool lifecycleCleanupOk = false;
        string staDiag = "";

        var sta = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application
                    {
                        ShutdownMode = ShutdownMode.OnExplicitShutdown,
                    };
                    app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                }

                var win = new IslandWindow();
                var closed = false;
                try
                {
                    long clockMs = 10_000;
                    Point? cursor = new Point(440, 300);
                    win.ClockMsOverrideForTest = () => clockMs;
                    win.CursorPositionOverrideForTest = () => cursor;

                    win.SetActivityForTest(new IslandActivity
                    {
                        Id = "media:dothover",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE8D6",
                        Title = "Smooth Hover Track",
                        Subtitle = "IslandX",
                        WantsMainSlot = true,
                    });

                    // 5a. 非灵动点普通 Pill / Expanded 态：HoverZone 必须保持关闭，保障圆角外点击穿透
                    StepUntilRest(win);
                    var pillNoHit = win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsHoverZoneHitTestVisible
                        && !win.IsRenderHooked;

                    win.ToggleExpanded();
                    StepUntilRest(win);
                    var expandedNoHit = win.CurrentVisualState == IslandVisualState.Expanded
                        && !win.IsHoverZoneHitTestVisible
                        && !win.IsRenderHooked;

                    win.ToggleExpanded();
                    StepUntilRest(win);
                    normalClickThroughOk = pillNoHit && expandedNoHit;

                    // 5b. 启用灵动点模式：缩至 68×8、顶缘锚定磁吸区 188×36 且停稳摘除渲染循环
                    win.SetDotMode(true);
                    StepUntilRest(win);
                    var dotHz = win.CurrentHoverZoneSizeForTest;
                    dotInitOk = win.CurrentVisualState == IslandVisualState.Dot
                        && Math.Abs(win.CurrentWidth - 68.0) < 0.5
                        && Math.Abs(win.CurrentHeight - 8.0) < 0.5
                        && win.IsHoverZoneHitTestVisible
                        && win.HoverZone.VerticalAlignment == VerticalAlignment.Top
                        && Math.Abs(win.HoverScale.CenterY) < 0.001
                        && dotHz.Width >= 184.0
                        && dotHz.Height >= 34.0
                        && !win.IsRenderHooked;

                    // 5c. 屏幕顶缘 y=0 磁吸命中：平滑展开为胶囊，HoverZone 同步膨胀覆盖，且无 PeekScale 抖动
                    cursor = new Point(440, 0);
                    win.SimulatePointerEnterForTest(fromZone: true);
                    var enteredPillImmediately = win.CurrentVisualState == IslandVisualState.Pill
                        && win.IsDotHoverEngaged
                        && win.IsHoverZoneHitTestVisible;
                    var pillTargetWidth = win.TargetWidthForTest;

                    StepUntilRest(win);
                    var expandedHz = win.CurrentHoverZoneSizeForTest;
                    var settledPillWidth = win.CurrentWidth;
                    hoverExpandOk = enteredPillImmediately
                        && win.CurrentVisualState == IslandVisualState.Pill
                        && settledPillWidth >= 190.0
                        && Math.Abs(win.CurrentHeight - 40.0) < 0.5
                        && Math.Abs(win.TargetWidthForTest - pillTargetWidth) < 0.01
                        && win.IsHoverZoneHitTestVisible
                        && expandedHz.Width >= settledPillWidth + (DotHoverPolicy.LeavePadX * 2.0) - 0.5
                        && expandedHz.Height >= topMargin + 40.0 + DotHoverPolicy.LeavePadBottom - 0.5
                        && !win.IsRenderHooked;

                    // 5d. HoverZone → IslandBody 交接（WPF 先 Leave 后 Enter）及宽限期内多次快速进出：零振荡、目标宽不变
                    var zeroOscillation = true;
                    cursor = new Point(440, 24);
                    for (var i = 0; i < 5; i++)
                    {
                        var leaveZone = (i % 2) == 0;
                        win.SimulatePointerLeaveForTest(fromZone: leaveZone);
                        if (win.CurrentVisualState != IslandVisualState.Pill
                            || !win.IsDotHoverEngaged
                            || !win.IsDotLeaveTimerRunning
                            || !win.IsHoverZoneHitTestVisible
                            || Math.Abs(win.TargetWidthForTest - pillTargetWidth) > 0.01)
                        {
                            zeroOscillation = false;
                            break;
                        }

                        win.StepRenderFrameForTest(0.016);

                        win.SimulatePointerEnterForTest(fromZone: !leaveZone);
                        if (win.CurrentVisualState != IslandVisualState.Pill
                            || !win.IsDotHoverEngaged
                            || win.IsDotLeaveTimerRunning
                            || Math.Abs(win.CurrentWidth - settledPillWidth) > 0.5
                            || Math.Abs(win.TargetWidthForTest - pillTargetWidth) > 0.01)
                        {
                            zeroOscillation = false;
                            break;
                        }
                    }
                    handoffAndGraceOk = zeroOscillation;

                    // 5e. 离开 IslandBody 但真实光标仍在底缘膨胀迟滞缓冲内（y=56 <= 60）：宽限到期复核后继续稳住胶囊
                    cursor = new Point(440, 56);
                    win.SimulatePointerLeaveForTest(fromZone: false);
                    win.SimulatePointerLeaveForTest(fromZone: true);
                    win.TriggerDotLeaveGraceTickForTest();
                    paddedHoldOk = win.CurrentVisualState == IslandVisualState.Pill
                        && win.IsDotHoverEngaged
                        && win.IsDotLeaveTimerRunning
                        && win.IsHoverZoneHitTestVisible;

                    // 5f. 真实光标移出膨胀边界（y=90）并持续满宽限期：干净收回至 Dot、阻断收缩期边缘扫过重触、停稳 0 CPU
                    cursor = new Point(440, 90);
                    clockMs = 11_000;
                    win.TriggerDotLeaveGraceTickForTest();

                    var collapsedStarted = win.CurrentVisualState == IslandVisualState.Dot
                        && !win.IsDotHoverEngaged
                        && !win.IsDotLeaveTimerRunning
                        && Math.Abs(win.CurrentHoverZoneSizeForTest.Width - DotHoverPolicy.CoreHitWidth) < 0.5
                        && Math.Abs(win.CurrentHoverZoneSizeForTest.Height - DotHoverPolicy.CoreHitHeight) < 0.5;

                    // 模拟收回途中（+50ms，胶囊尚未缩完）边缘扫过外侧光标 (560, 25)：必须被冷却期拦截
                    for (var f = 0; f < 4; f++) win.StepRenderFrameForTest(0.016);
                    clockMs = 11_050;
                    cursor = new Point(560, 25);
                    win.SimulatePointerEnterForTest(fromZone: false);
                    var blockedDuringCollapse = win.CurrentVisualState == IslandVisualState.Dot
                        && !win.IsDotHoverEngaged;
                    win.SimulatePointerLeaveForTest(fromZone: false);

                    // 推进至完全静止：回到 68×8 且 UnhookRender() 达到 0 空闲 CPU
                    StepUntilRest(win);
                    var restedAtDot = win.CurrentVisualState == IslandVisualState.Dot
                        && Math.Abs(win.CurrentWidth - 68.0) < 0.5
                        && Math.Abs(win.CurrentHeight - 8.0) < 0.5
                        && !win.IsRenderHooked;

                    // 冷却期过后（+220ms）重新悬停顶缘核心区：顺利再次展开为胶囊
                    clockMs = 11_220;
                    cursor = new Point(440, 8);
                    win.SimulatePointerEnterForTest(fromZone: true);
                    var reenteredAfterCooldown = win.CurrentVisualState == IslandVisualState.Pill
                        && win.IsDotHoverEngaged;

                    collapseAndAntiRetriggerOk = collapsedStarted
                        && blockedDuringCollapse
                        && restedAtDot
                        && reenteredAfterCooldown;

                    // 5f2. D3 灵动点模式放歌悬空纯声波：放歌隐底壳悬浮 11 根声波条（68×14）、悬停凝壳展开、离开复归声波、暂停归位 68×8 且 0% CPU、后台音乐与关频谱联动
                    win.SetDotMode(true);
                    cursor = new Point(440, 200);
                    win.SimulatePointerLeaveForTest(fromZone: true);
                    win.TriggerDotLeaveGraceTickForTest();
                    StepUntilRest(win);

                    var playingAct = new IslandActivity
                    {
                        Id = "media:dothover",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE8D6",
                        Title = "過去を喰らう",
                        Subtitle = "花譜 KAF",
                        IsPlaying = true,
                        AccentColor = Color.FromRgb(0xFF, 0x9F, 0xC4),
                        WantsMainSlot = true,
                    };
                    win.SetActivityForTest(playingAct);
                    win.SetDotSpectrumValuesForTest([0.92f, 0.80f, 0.68f, 0.56f, 0.44f, 0.34f]);
                    StepUntilRest(win);

                    var d3Active = win.CurrentVisualState == IslandVisualState.Dot
                        && win.IsDotMusicVisualizerActiveForTest
                        && win.DotSpectrum.Visibility == Visibility.Visible
                        && win.DotSpectrum.Opacity > 0.99
                        && win.BodyShape.Opacity < 0.01
                        && Math.Abs(win.CurrentWidth - 68.0) < 0.5
                        && Math.Abs(win.CurrentHeight - DotSpectrumVisualizer.DotVisualizerHeight) < 0.5;

                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        Directory.CreateDirectory(shotDir);
                        win.SetLightSurfaceForTest(light: false, immediate: true);
                        win.SetDotSpectrumValuesForTest([0.92f, 0.80f, 0.68f, 0.56f, 0.44f, 0.34f]);
                        win.StepRenderFrameForTest(0.016);
                        SaveDotShot(win, Path.Combine(shotDir, "01-d3-dot-bars-light-bg.png"), Color.FromRgb(0xF3, 0xF2, 0xEC));

                        win.SetLightSurfaceForTest(light: true, immediate: true);
                        win.SetDotSpectrumValuesForTest([0.92f, 0.80f, 0.68f, 0.56f, 0.44f, 0.34f]);
                        win.StepRenderFrameForTest(0.016);
                        SaveDotShot(win, Path.Combine(shotDir, "02-d3-dot-bars-dark-bg.png"), Color.FromRgb(0x16, 0x18, 0x22));

                        win.SetLightSurfaceForTest(light: false, immediate: true);
                        win.StepRenderFrameForTest(0.016);
                    }

                    // 悬停瞬间凝出底壳展开为胶囊，声波隐去
                    clockMs = 12_000;
                    cursor = new Point(440, 4);
                    win.SimulatePointerEnterForTest(fromZone: true);
                    StepUntilRest(win);
                    var d3HoverSolid = win.CurrentVisualState == IslandVisualState.Pill
                        && win.BodyShape.Opacity > 0.99
                        && win.DotSpectrum.Visibility == Visibility.Collapsed;

                    // 离开收回后重新化作悬空声波
                    cursor = new Point(440, 140);
                    win.SimulatePointerLeaveForTest(fromZone: true);
                    clockMs = 12_500;
                    win.TriggerDotLeaveGraceTickForTest();
                    StepUntilRest(win);
                    var d3ReturnBars = win.CurrentVisualState == IslandVisualState.Dot
                        && win.BodyShape.Opacity < 0.01
                        && win.DotSpectrum.Opacity > 0.99;

                    // 暂停后平滑归位 68×8 静默底壳且 0% CPU
                    win.SetActivityForTest(playingAct with { IsPlaying = false });
                    StepUntilRest(win);
                    var d3PauseRest = win.CurrentVisualState == IslandVisualState.Dot
                        && !win.IsDotMusicVisualizerActiveForTest
                        && win.BodyShape.Opacity > 0.99
                        && win.DotSpectrum.Visibility == Visibility.Collapsed
                        && Math.Abs(win.CurrentHeight - 8.0) < 0.5
                        && !win.IsRenderHooked;

                    // 非音乐活动占位时后台放歌同样展示 D3 悬空声波；关掉频谱开关后立刻回落 68×8
                    win.SetActivityForTest(new IslandActivity
                    {
                        Id = "clock:now",
                        ProviderId = "clock",
                        Priority = ActivityPriority.Normal,
                        Title = "16:40",
                        WantsMainSlot = true,
                    });
                    win.SetBackgroundMediaPulseForTest(playing: true, accent: Color.FromRgb(0x63, 0xD2, 0xFF));
                    StepUntilRest(win);
                    var d3BgActive = win.CurrentVisualState == IslandVisualState.Dot
                        && win.DotSpectrum.Opacity > 0.99
                        && win.BodyShape.Opacity < 0.01;

                    win.SetMediaPulseEnabled(false);
                    StepUntilRest(win);
                    var d3PulseOffRest = win.CurrentVisualState == IslandVisualState.Dot
                        && win.BodyShape.Opacity > 0.99
                        && win.DotSpectrum.Visibility == Visibility.Collapsed
                        && Math.Abs(win.CurrentHeight - 8.0) < 0.5;
                    win.SetMediaPulseEnabled(true);
                    win.SetBackgroundMediaPulseForTest(playing: null);
                    win.SetActivityForTest(playingAct with { IsPlaying = false });
                    StepUntilRest(win);

                    dotVisualizerOk = d3Active && d3HoverSolid && d3ReturnBars && d3PauseRest && d3BgActive && d3PulseOffRest;

                    // 5g. 生命周期清理：SetDotMode(false) 与 OnClosed 均停掉 _dotLeaveTimer 且不残留渲染钩子
                    clockMs = 13_000;
                    cursor = new Point(440, 8);
                    win.SimulatePointerEnterForTest(fromZone: true);
                    cursor = new Point(440, 120);
                    win.SimulatePointerLeaveForTest(fromZone: true);
                    var timerArmedBeforeDisable = win.IsDotLeaveTimerRunning;
                    win.SetDotMode(false);
                    var cleanedOnDisable = timerArmedBeforeDisable
                        && !win.IsDotLeaveTimerRunning
                        && !win.IsDotHoverEngaged
                        && win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsHoverZoneHitTestVisible;

                    win.SetDotMode(true);
                    clockMs = 13_500;
                    cursor = new Point(440, 10);
                    win.SimulatePointerEnterForTest(fromZone: true);
                    cursor = new Point(440, 120);
                    win.SimulatePointerLeaveForTest(fromZone: true);
                    var timerArmedBeforeClose = win.IsDotLeaveTimerRunning;
                    win.Close();
                    closed = true;
                    var cleanedOnClose = timerArmedBeforeClose
                        && !win.IsDotLeaveTimerRunning
                        && !win.IsRenderHooked;

                    lifecycleCleanupOk = cleanedOnDisable && cleanedOnClose;

                    staDiag = $"clickThrough={normalClickThroughOk}, dotInit={dotInitOk}(hz={dotHz.Width:F0}x{dotHz.Height:F0}), "
                        + $"expand={hoverExpandOk}(w={settledPillWidth:F0},hz={expandedHz.Width:F0}x{expandedHz.Height:F0}), "
                        + $"grace={handoffAndGraceOk}, padHold={paddedHoldOk}, "
                        + $"collapse={collapseAndAntiRetriggerOk}(start={collapsedStarted},block={blockedDuringCollapse},rest={restedAtDot},reenter={reenteredAfterCooldown}), "
                        + $"d3=({d3Active},{d3HoverSolid},{d3ReturnBars},{d3PauseRest},{d3BgActive},{d3PulseOffRest}), "
                        + $"cleanup={lifecycleCleanupOk}(dis={cleanedOnDisable},cls={cleanedOnClose})";
                }
                finally
                {
                    if (!closed) win.Close();
                }
            }
            catch (Exception ex)
            {
                staError = ex.ToString();
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(15_000))
            staError = "STA 线程超时";

        Check("STA：普通 Pill/Expanded 态保持 HoverZone 关闭，不破坏圆角外点击穿透",
            staError is null && normalClickThroughOk,
            staError ?? staDiag);

        Check("STA：灵动点初始 68×8、顶缘锚定磁吸区≥184×34 且静止摘除渲染循环",
            staError is null && dotInitOk,
            staError ?? staDiag);

        Check("STA：顶缘 y=0 悬停平滑展开 Dot→Pill、感应区无缝外扩且无 PeekScale 宽度跳变",
            staError is null && hoverExpandOk,
            staError ?? staDiag);

        Check("STA：HoverZone↔IslandBody 交接及宽限期内频繁进出保持胶囊稳如磐石（零鬼畜振荡）",
            staError is null && handoffAndGraceOk,
            staError ?? staDiag);

        Check("STA：真实光标停留于膨胀迟滞缓冲内时宽限复核继续保持胶囊不收回",
            staError is null && paddedHoldOk,
            staError ?? staDiag);

        Check("STA：持续移出边界后干净收回 Dot、冷却期阻断收缩边缘重触、停稳 0 空闲 CPU 且冷却后可再展开",
            staError is null && collapseAndAntiRetriggerOk,
            staError ?? staDiag);

        Check("STA：D3 灵动点放歌悬空纯声波（隐底壳 68×14 悬浮 11 竖条、悬停凝壳展开、离开复归声波、暂停回 68×8 0% CPU、后台音乐与频谱开关联动）",
            staError is null && dotVisualizerOk,
            staError ?? staDiag);

        Check("STA：SetDotMode(false) 与窗口 OnClosed 均彻底停止离场宽限计时器与渲染循环",
            staError is null && lifecycleCleanupOk,
            staError ?? staDiag);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void SaveDotShot(IslandWindow win, string path, Color backdropColor)
    {
        var w = 560.0;
        var h = Math.Max(140.0, win.CanvasHeight);
        win.IslandBody.Measure(new Size(w, h));
        win.IslandBody.Arrange(new Rect(0, 0, w, h));
        win.IslandBody.UpdateLayout();

        const int shotW = 140;
        const int shotH = 44;
        var cropX = (w - shotW) * 0.5;
        var cropY = (h - shotH) * 0.5;
        var rtb = new RenderTargetBitmap(shotW * 2, shotH * 2, 192, 192, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new SolidColorBrush(backdropColor);
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, shotW, shotH));
            var vb = new VisualBrush(win.IslandBody)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(cropX, cropY, shotW, shotH),
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, shotW, shotH));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void StepUntilRest(IslandWindow win, int maxFrames = 240)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
        {
            win.StepRenderFrameForTest(0.016);
        }
    }
}
