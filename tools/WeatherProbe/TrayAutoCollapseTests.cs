using System.Windows;
using Shima;
using Shima.Contracts;
using Shima.Providers;

namespace WeatherProbe;

/// <summary>
/// 托盘图标 / 托盘菜单 / 全局热键外部展开后的空闲自动收起回归测试套件：
/// 覆盖自动收起计时启停、悬停与交互期暂停、离开后切回正常离场宽限、
/// 再次点击托盘立即收起与窗口关闭零泄漏。
/// </summary>
public static class TrayAutoCollapseTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 托盘展开自动收起与交互保护自检（STA IslandWindow）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        RunOnSta(() =>
        {
            // ---- 1. 托盘触发展开后启动 4.0s 自动收起计时，超时自动平滑收起（胶囊态 + 灵动点态）----
            {
                var win = new IslandWindow();
                try
                {
                    Point? cursor = new Point(820, 960); // 任务栏托盘区，远在岛体之外
                    win.CursorPositionOverrideForTest = () => cursor;
                    win.SetActivityForTest(MakeMediaActivity());
                    StepUntilRest(win);

                    var initialPill = win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsCollapseTimerRunningForTest;

                    // 模拟托盘图标点击 / 托盘菜单触发 ToggleExpanded
                    win.ToggleExpanded();
                    var expandedArmed = win.CurrentVisualState == IslandVisualState.Expanded
                        && win.IsCollapseTimerRunningForTest
                        && win.CollapseTimerIntervalForTest == IslandWindow.RemoteExpandAutoCollapseDelay;

                    // 模拟空闲超时到期：平滑收回至 Pill，计时器彻底停止且渲染循环摘除（0% 空闲 CPU）
                    win.TriggerCollapseTimerTickForTest();
                    StepUntilRest(win);
                    var collapsedToPill = win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsCollapseTimerRunningForTest
                        && !win.IsRenderHooked;

                    // 灵动点模式下同样生效：托盘展开 -> 4.0s 超时 -> 平滑收回至 68×8 Dot
                    win.SetDotMode(true);
                    StepUntilRest(win);
                    var inDotBefore = win.CurrentVisualState == IslandVisualState.Dot;
                    win.ToggleExpanded();
                    var dotExpandedArmed = win.CurrentVisualState == IslandVisualState.Expanded
                        && win.IsCollapseTimerRunningForTest
                        && win.CollapseTimerIntervalForTest == IslandWindow.RemoteExpandAutoCollapseDelay;

                    win.TriggerCollapseTimerTickForTest();
                    StepUntilRest(win);
                    var collapsedToDot = win.CurrentVisualState == IslandVisualState.Dot
                        && !win.IsCollapseTimerRunningForTest
                        && !win.IsRenderHooked;

                    Check("托盘触发展开自动启动 4.0s 收起计时，超时平滑收回且停表（胶囊态 + 灵动点态）",
                        initialPill && expandedArmed && collapsedToPill && inDotBefore && dotExpandedArmed && collapsedToDot,
                        $"init={initialPill}, armed={expandedArmed}(iv={win.CollapseTimerIntervalForTest.TotalMilliseconds}ms), pill={collapsedToPill}, dot=({inDotBefore}/{dotExpandedArmed}/{collapsedToDot})");
                }
                finally
                {
                    win.Close();
                }
            }

            // ---- 2. 展开期间鼠标进入岛体时暂停自动收起，鼠标离开后切换为 2.5s 正常离场宽限再收起 ----
            {
                var win = new IslandWindow();
                try
                {
                    Point? cursor = new Point(820, 960);
                    win.CursorPositionOverrideForTest = () => cursor;
                    win.SetActivityForTest(MakeMediaActivity());
                    StepUntilRest(win);

                    win.ToggleExpanded();
                    var armedOnRemoteExpand = win.CurrentVisualState == IslandVisualState.Expanded
                        && win.IsCollapseTimerRunningForTest
                        && win.CollapseTimerIntervalForTest == IslandWindow.RemoteExpandAutoCollapseDelay;

                    // 用户将鼠标移入岛体：立即停止自动收起计时，不半路抢收
                    cursor = new Point(440, 60);
                    win.SimulatePointerEnterForTest(fromZone: false);
                    var pausedOnEnter = !win.IsCollapseTimerRunningForTest
                        && win.CurrentVisualState == IslandVisualState.Expanded;

                    // 即使此时发生定时回调也不得收起
                    win.TriggerCollapseTimerTickForTest();
                    var stayedWhileHovering = win.CurrentVisualState == IslandVisualState.Expanded
                        && !win.IsCollapseTimerRunningForTest;

                    // 鼠标离开岛体：切回 2.5s 正常离场宽限
                    cursor = new Point(820, 960);
                    win.SimulatePointerLeaveForTest(fromZone: false);
                    var rearmedOnLeave = win.IsCollapseTimerRunningForTest
                        && win.CollapseTimerIntervalForTest == IslandWindow.LeaveCollapseDelay
                        && win.CurrentVisualState == IslandVisualState.Expanded;

                    // 离场宽限到期后平滑收起并停表
                    win.TriggerCollapseTimerTickForTest();
                    StepUntilRest(win);
                    var collapsedAfterLeave = win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsCollapseTimerRunningForTest
                        && !win.IsRenderHooked;

                    Check("展开期间鼠标进入暂停自动收起，离开后切回 2.5s 离场宽限并平滑收回",
                        armedOnRemoteExpand && pausedOnEnter && stayedWhileHovering && rearmedOnLeave && collapsedAfterLeave,
                        $"armed={armedOnRemoteExpand}, paused={pausedOnEnter}, hoverStay={stayedWhileHovering}, leaveRearm={rearmedOnLeave}, collapsed={collapsedAfterLeave}");
                }
                finally
                {
                    win.Close();
                }
            }

            // ---- 3. 正在操作进度条 / 音量滑块 / 拖出文件时暂停自动收起，交互结束后恢复收起 ----
            {
                var win = new IslandWindow();
                try
                {
                    Point? cursor = new Point(820, 960);
                    win.CursorPositionOverrideForTest = () => cursor;
                    win.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                        TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(200), true, true);
                    win.SeekOverrideForTest = _ => Task.FromResult(true);
                    win.SetActivityForTest(MakeMediaActivity());
                    StepUntilRest(win);

                    // 3a. 进度条拖动中：停止计时且不抢收；松手提交后且鼠标不在岛上 -> 恢复 2.5s 自动收起
                    win.ToggleExpanded();
                    var seekDragStarted = win.SimulateProgressSeekDragForTest(0.5, commit: false).Result;
                    var seekPaused = seekDragStarted && !win.IsCollapseTimerRunningForTest;
                    win.TriggerCollapseTimerTickForTest();
                    var seekHeldExpanded = win.CurrentVisualState == IslandVisualState.Expanded;
                    _ = win.SimulateProgressSeekDragForTest(0.6, commit: true);
                    var seekResumedTimer = win.IsCollapseTimerRunningForTest
                        && win.CollapseTimerIntervalForTest == IslandWindow.LeaveCollapseDelay;
                    win.TriggerCollapseTimerTickForTest();
                    StepUntilRest(win);
                    var seekCollapsedAfter = win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsCollapseTimerRunningForTest;

                    // 3b. 音量滑块拖动中：停止计时且不抢收；结束拖动后恢复 2.5s 自动收起
                    win.ToggleExpanded();
                    win.SetDraggingVolumeForTest(true);
                    var volPaused = !win.IsCollapseTimerRunningForTest;
                    win.TriggerCollapseTimerTickForTest();
                    var volHeldExpanded = win.CurrentVisualState == IslandVisualState.Expanded;
                    win.SetDraggingVolumeForTest(false);
                    var volResumedTimer = win.IsCollapseTimerRunningForTest
                        && win.CollapseTimerIntervalForTest == IslandWindow.LeaveCollapseDelay;
                    win.TriggerCollapseTimerTickForTest();
                    StepUntilRest(win);
                    var volCollapsedAfter = win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsCollapseTimerRunningForTest;

                    // 3c. 文件拖出中：不抢收并续期，拖出结束后下一拍收起
                    win.ToggleExpanded();
                    win.SetDraggingOutForTest(true);
                    win.TriggerCollapseTimerTickForTest();
                    var dragOutHeld = win.CurrentVisualState == IslandVisualState.Expanded
                        && win.IsCollapseTimerRunningForTest
                        && win.CollapseTimerIntervalForTest == IslandWindow.LeaveCollapseDelay;
                    win.SetDraggingOutForTest(false);
                    win.TriggerCollapseTimerTickForTest();
                    StepUntilRest(win);
                    var dragOutCollapsed = win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsCollapseTimerRunningForTest;

                    Check("交互期（进度条拖动 / 音量滑块 / 拖出文件）不半路抢收，结束后自动收回",
                        seekPaused && seekHeldExpanded && seekResumedTimer && seekCollapsedAfter
                        && volPaused && volHeldExpanded && volResumedTimer && volCollapsedAfter
                        && dragOutHeld && dragOutCollapsed,
                        $"seek=({seekPaused}/{seekHeldExpanded}/{seekResumedTimer}/{seekCollapsedAfter}), vol=({volPaused}/{volHeldExpanded}/{volResumedTimer}/{volCollapsedAfter}), dragOut=({dragOutHeld}/{dragOutCollapsed})");
                }
                finally
                {
                    win.Close();
                }
            }

            // ---- 4. 再次点击托盘立即收起并清表（零泄漏）+ 直接点击岛体不误启外部收起计时 + 关闭窗口停表 ----
            {
                var win = new IslandWindow();
                var closedTimerStopped = false;
                var retoggleCollapsed = false;
                var directClickNoPrematureTimer = false;
                try
                {
                    Point? cursor = new Point(820, 960);
                    win.CursorPositionOverrideForTest = () => cursor;
                    win.SetActivityForTest(MakeMediaActivity());
                    StepUntilRest(win);

                    // 再次点击托盘立即收起并彻底停掉计时器
                    win.ToggleExpanded();
                    var firstExpandArmed = win.CurrentVisualState == IslandVisualState.Expanded
                        && win.IsCollapseTimerRunningForTest;
                    win.ToggleExpanded();
                    StepUntilRest(win);
                    retoggleCollapsed = firstExpandArmed
                        && win.CurrentVisualState == IslandVisualState.Pill
                        && !win.IsCollapseTimerRunningForTest
                        && !win.IsRenderHooked;

                    // 指针就在岛体上直接左键展开：不启动远程收起计时，直到离开才走 2.5s 宽限
                    cursor = new Point(440, 20);
                    win.SimulatePointerEnterForTest(fromZone: false);
                    win.ToggleExpanded();
                    directClickNoPrematureTimer = win.CurrentVisualState == IslandVisualState.Expanded
                        && !win.IsCollapseTimerRunningForTest;
                    win.ToggleExpanded();
                    cursor = new Point(820, 960);
                    win.SimulatePointerLeaveForTest(fromZone: false);
                    StepUntilRest(win);

                    // 展开计时运行中关闭窗口 -> OnClosed 必须彻底停表（零泄漏）
                    win.ToggleExpanded();
                    var armedBeforeClose = win.IsCollapseTimerRunningForTest;
                    win.Close();
                    closedTimerStopped = armedBeforeClose && !win.IsCollapseTimerRunningForTest;
                }
                finally
                {
                    try { win.Close(); } catch { }
                }

                Check("再次点击托盘立即收起清表、直接点岛不误启外部计时、关闭窗口零泄漏",
                    retoggleCollapsed && directClickNoPrematureTimer && closedTimerStopped,
                    $"retoggle={retoggleCollapsed}, directClick={directClickNoPrematureTimer}, closeStop={closedTimerStopped}");
            }
        });

        Console.WriteLine($"结果：{pass} 通过，{fail} 失败");
        return fail == 0;
    }

    private static IslandActivity MakeMediaActivity() => new()
    {
        Id = "media:tray-auto-collapse",
        ProviderId = "media",
        Priority = ActivityPriority.Normal,
        Glyph = "\uE8D6",
        Title = "Midnight City",
        Subtitle = "M83",
        Progress = 0.25,
        WantsMainSlot = true,
    };

    private static void StepUntilRest(IslandWindow win, int maxFrames = 180)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(1.0 / 60.0);
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new InvalidOperationException("STA test thread failed.", failure);
    }
}
