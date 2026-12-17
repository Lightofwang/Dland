using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Shima.Contracts;
using Shima.Core;
using Shima.Rendering;

namespace Shima
{
    /// <summary>
    /// 启动「发现更新 / Update Available」流体手写动画与点击跳转关于页逻辑。
    /// 复用与首次欢迎动画（<see cref="ShimaWelcomeView"/>）一致的胶囊舒展、双语原创贝塞尔手写描边、
    /// 丝光斜掠与零空闲 CPU 摘除纪律；不抢占首次欢迎与 Critical 级高危告警。
    /// </summary>
    public partial class IslandWindow
    {
        private readonly SpringValue _updateBannerOpacity = new(0, 280, 33.4);

        private bool _updateBannerActive;
        private Action? _updateBannerOnDone;
        private UpdateInfo? _pendingUpdateAnimation;
        private Action? _pendingUpdateOnDone;
        private string? _pendingVersionWelcome;
        private Action? _pendingVersionWelcomeOnDone;

        /// <summary>点击「发现更新 / Update Available」胶囊时跳转设置窗口「关于」页，由 App 接线。</summary>
        public Action? OnOpenAboutSettings { get; set; }

        internal bool IsUpdateBannerActiveForTest => _updateBannerActive;
        internal bool HasPendingUpdateAnimationForTest => _pendingUpdateAnimation is not null;
        internal string UpdateBannerVersionForTest => UpdateView.VersionTag;
        internal UpdateBannerMode UpdateBannerModeForTest => UpdateView.Mode;

        /// <summary>
        /// 播放「Update Available / 发现更新」启动胶囊动画（~3.6s）：
        /// 胶囊平滑舒展至 340 × 72，按当前语言逐笔手写「Update Available」或「发现更新」，
        /// 随后版本徽章与点击提示轻浮入场，点击岛体立即进入设置 → 关于页，完播自动回弹并摘除帧循环（0% 空闲 CPU）。
        /// 若首次欢迎动画或 Critical 高危告警正在显示，自动排队延后播放，绝不覆盖。
        /// </summary>
        public void PlayUpdateAvailableAnimation(UpdateInfo info, Action? onDone = null)
        {
            if (_isClosed || info is null) return;

            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.BeginInvoke(() => PlayUpdateAvailableAnimation(info, onDone));
                return;
            }

            if (_isClosed) return;

            // 尊重首次欢迎动画与 Critical 级高危告警：排队等待其结束后再播放
            if (_welcomeActive || _activity?.Priority == ActivityPriority.Critical)
            {
                _pendingUpdateAnimation = info;
                _pendingUpdateOnDone = onDone;
                return;
            }

            _pendingUpdateAnimation = null;
            _pendingUpdateOnDone = null;

            StartUpdateBanner(UpdateBannerMode.UpdateAvailable, NormalizeUpdateVersionTag(info), onDone);
        }

        /// <summary>
        /// 播放升级后首次启动的「Welcome to vX.Y.Z」流体手写动画（~3.6s）：
        /// 胶囊平滑舒展至 340 × 72，逐笔手写「Welcome to vX.Y.Z」并附带 -26° 丝光掠过与版本更新提示，
        /// 点击可直达设置关于页，完播自动回弹并摘除渲染循环（0% 空闲 CPU）。
        /// </summary>
        public void PlayVersionWelcomeAnimation(string version, Action? onDone = null)
        {
            if (_isClosed || string.IsNullOrWhiteSpace(version)) return;

            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.BeginInvoke(() => PlayVersionWelcomeAnimation(version, onDone));
                return;
            }

            if (_isClosed) return;

            var normalized = NormalizeRawVersionTag(version);

            if (_welcomeActive || _activity?.Priority == ActivityPriority.Critical)
            {
                _pendingVersionWelcome = normalized;
                _pendingVersionWelcomeOnDone = onDone;
                return;
            }

            _pendingVersionWelcome = null;
            _pendingVersionWelcomeOnDone = null;

            StartUpdateBanner(UpdateBannerMode.VersionWelcome, normalized, onDone);
        }

        private void StartUpdateBanner(UpdateBannerMode mode, string versionTag, Action? onDone)
        {
            DismissBootGreeting(applyState: false);
            ClearCompetingOverlaysFor(OverlayTarget.StandardActivity);
            if (_toolbarOpen) SetToolbarOpen(false);
            if (_snapshotActive) EndContentTransition();

            _expanded = false;
            _collapseTimer.Stop();
            _dotLeaveTimer.Stop();

            if (_updateBannerActive)
            {
                UpdateView.Stop();
            }

            _updateBannerActive = true;
            _updateBannerOnDone = onDone;

            UpdateView.Mode = mode;
            UpdateView.IsLightSurface = _lightSurface.Current > 0.5;
            UpdateView.DisplayLanguage = Loc.Current;
            UpdateView.VersionTag = versionTag;
            UpdateView.Visibility = Visibility.Visible;

            if (MotionPreferences.IsReducedMotion)
            {
                // 减少动画模式：跳过淡入与胶囊缩放形变，直接显示完整尺寸与全不透明手写终态
                UpdateView.Opacity = 1.0;
                _width.SnapTo(ShimaUpdateView.TargetPillWidth);
                _height.SnapTo(ShimaUpdateView.TargetPillHeight);
                _radius.SnapTo(ShimaUpdateView.TargetPillHeight / 2.0);
                _compactOpacity.SnapTo(0);
                _expandedOpacity.SnapTo(0);
                _bootGreetingOpacity.SnapTo(0);
                _updateBannerOpacity.SnapTo(1);

                ApplyState(animate: false);
                ApplyVisuals();
            }
            else
            {
                UpdateView.Opacity = 0.0;
                _updateBannerOpacity.SnapTo(0);
                ApplyState(animate: true);
            }

            UpdateView.Start(OnUpdateAvailableAnimationCompleted);
        }

        private static string NormalizeUpdateVersionTag(UpdateInfo info)
        {
            var raw = !string.IsNullOrWhiteSpace(info.Tag) ? info.Tag.Trim() : info.Version.Trim();
            return NormalizeRawVersionTag(raw);
        }

        private static string NormalizeRawVersionTag(string? raw)
        {
            var s = raw?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(s)) return "v1.0.0";
            return s.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                ? "v" + s[1..]
                : "v" + s;
        }

        private void OnUpdateAvailableAnimationCompleted()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!_isClosed)
                    _ = Dispatcher.BeginInvoke(OnUpdateAvailableAnimationCompleted);
                return;
            }

            var callback = _updateBannerOnDone;
            _updateBannerOnDone = null;

            if (!_updateBannerActive)
            {
                callback?.Invoke();
                return;
            }

            _updateBannerActive = false;
            UpdateView.Stop();
            UpdateView.Visibility = Visibility.Collapsed;

            if (!_isClosed)
                ApplyMotionAwareState();

            callback?.Invoke();
        }

        private bool HandleUpdateBannerClick()
        {
            if (!_updateBannerActive) return false;

            StopUpdateAvailableAnimation(applyState: true, invokeOnDone: true);
            OnOpenAboutSettings?.Invoke();
            return true;
        }

        private void DismissUpdateAnimationForCritical()
        {
            if (!_updateBannerActive) return;
            StopUpdateAvailableAnimation(applyState: false, invokeOnDone: true);
        }

        private void StopUpdateAvailableAnimation(bool applyState, bool invokeOnDone)
        {
            var callback = _updateBannerOnDone;
            _updateBannerOnDone = null;

            if (!_updateBannerActive)
            {
                if (invokeOnDone) callback?.Invoke();
                return;
            }

            _updateBannerActive = false;
            UpdateView.Stop();
            UpdateView.Visibility = Visibility.Collapsed;

            if (applyState && !_isClosed)
                ApplyMotionAwareState();

            if (invokeOnDone)
                callback?.Invoke();
        }

        private void MaybeCollapseUpdateView()
        {
            if (_updateBannerActive) return;
            if (!_updateBannerOpacity.IsAtRest || _updateBannerOpacity.Current > 0.004) return;

            if (UpdateView.Visibility == Visibility.Visible)
                UpdateView.Visibility = Visibility.Collapsed;
        }

        private void OnWelcomeCompletedMaybePlayQueuedUpdate()
        {
            if (_isClosed) return;
            TryDrainPendingUpdateAnimation();
        }

        private void TryDrainPendingUpdateAnimation()
        {
            if (_isClosed || _welcomeActive || _updateBannerActive) return;
            if (_activity?.Priority == ActivityPriority.Critical) return;

            if (_pendingVersionWelcome is { } pendingVer)
            {
                var vcb = _pendingVersionWelcomeOnDone;
                _pendingVersionWelcome = null;
                _pendingVersionWelcomeOnDone = null;

                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (_isClosed) return;
                    if (_welcomeActive || _activity?.Priority == ActivityPriority.Critical)
                    {
                        _pendingVersionWelcome = pendingVer;
                        _pendingVersionWelcomeOnDone = vcb;
                        return;
                    }
                    PlayVersionWelcomeAnimation(pendingVer, vcb);
                });
                return;
            }

            if (_pendingUpdateAnimation is not { } pending) return;

            var cb = _pendingUpdateOnDone;
            _pendingUpdateAnimation = null;
            _pendingUpdateOnDone = null;

            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_isClosed) return;
                if (_welcomeActive || _activity?.Priority == ActivityPriority.Critical)
                {
                    _pendingUpdateAnimation = pending;
                    _pendingUpdateOnDone = cb;
                    return;
                }
                PlayUpdateAvailableAnimation(pending, cb);
            });
        }

        private void DisposeUpdateAnimation()
        {
            _pendingUpdateAnimation = null;
            _pendingUpdateOnDone = null;
            _pendingVersionWelcome = null;
            _pendingVersionWelcomeOnDone = null;
            StopUpdateAvailableAnimation(applyState: false, invokeOnDone: false);
            _updateBannerOpacity.SnapTo(0);
        }

        /// <summary>STA 单元测试辅助：模拟用户点击正在播放的更新动画胶囊。</summary>
        internal bool TriggerUpdateBannerClickForTest() => HandleUpdateBannerClick();

        /// <summary>STA 截图与自检辅助：瞬切到更新动画的指定时刻、语言、版本号与深/浅岛面。</summary>
        internal void SnapUpdateForTest(double elapsedSeconds, bool lightSurface, UiLanguage language, string versionTag = "v1.1.0")
        {
            SnapUpdateBannerForTest(elapsedSeconds, lightSurface, language, versionTag, UpdateBannerMode.UpdateAvailable);
        }

        /// <summary>STA 截图与自检辅助：瞬切到升级后「Welcome to vX.Y.Z」动画指定时刻。</summary>
        internal void SnapVersionWelcomeForTest(double elapsedSeconds, bool lightSurface, UiLanguage language, string versionTag = "v1.1.1")
        {
            SnapUpdateBannerForTest(elapsedSeconds, lightSurface, language, versionTag, UpdateBannerMode.VersionWelcome);
        }

        private void SnapUpdateBannerForTest(
            double elapsedSeconds,
            bool lightSurface,
            UiLanguage language,
            string versionTag,
            UpdateBannerMode mode)
        {
            if (_isClosed) return;

            DismissBootGreeting(applyState: false);
            ClearCompetingOverlaysFor(OverlayTarget.StandardActivity);
            if (_toolbarOpen) SetToolbarOpenInstantForTest(false);
            if (_snapshotActive) EndContentTransition();

            SetLightSurfaceForTest(lightSurface, immediate: true);

            _expanded = false;
            _updateBannerActive = true;
            UpdateView.Stop();
            UpdateView.Mode = mode;
            UpdateView.IsLightSurface = lightSurface;
            UpdateView.DisplayLanguage = language;
            UpdateView.VersionTag = NormalizeRawVersionTag(versionTag);
            UpdateView.Visibility = Visibility.Visible;
            UpdateView.Opacity = 1.0;

            ApplyState(animate: false);
            UpdateView.StepToTimeForTest(elapsedSeconds);
            ApplyVisuals();
        }
    }
}

namespace Shima.Rendering
{
    /// <summary>胶囊手写更新视图模式：发现新版本提示，或升级完成后的版本欢迎。</summary>
    public enum UpdateBannerMode
    {
        UpdateAvailable,
        VersionWelcome,
    }
    /// <summary>
    /// 启动「Update Available / 发现更新」流体手写动画视图（目标胶囊 340 × 72 DIP）：
    /// 与 <see cref="ShimaWelcomeView"/> 同源视觉体系：
    /// - 英文模式：100% 原创流畅草书手写「Update Available」（6 笔含连笔主体、t 横与 i 点）；
    /// - 中文模式：100% 原创 33 笔标准笔顺行楷手写「发现更新」；
    /// - 胶囊内部伴随柔和环境微光、笔尖微芒、完笔 -26° 丝光斜掠及下方版本徽章与点击提示；
    /// - 支持深/浅双岛面主题，播放完毕、调用 <see cref="Stop"/> 或卸载时严格摘除
    ///   <see cref="CompositionTarget.Rendering"/>（0% 空闲 CPU）。
    /// </summary>
    public sealed class ShimaUpdateView : FrameworkElement
    {
        public const double TotalDurationSeconds = 3.60;
        public const double TargetPillWidth = 340.0;
        public const double TargetPillHeight = 72.0;

        // 阶段时序（秒）：总长 3.60s，紧凑优雅不冗长
        private const double BloomEnd = 0.36;
        private const double DrawStart = 0.30;
        private const double DrawEnd = 1.98;
        private const double BadgeStart = 1.55;
        private const double BadgeEnd = 2.05;
        private const double SheenStart = 2.02;
        private const double SheenEnd = 2.66;
        private const double DwellEnd = 3.15;
        private const double ExitEnd = 3.55;

        private const double MaxFrameDt = 0.05;
        private const double DefaultFrameDt = 1.0 / 120.0;
        // 减少动画模式：跳过逐笔书写与斜掠光效，直接静态展示完整手写终态与徽章/提示，停留 2.2s 后自动收起
        private const double ReducedMotionFinalStateTime = 2.85;
        private const double ReducedMotionHoldSeconds = 2.2;

        private const double EnStrokeThickness = 2.15;
        private const double EnTargetScale = 0.96;
        private const double ZhStrokeThickness = 2.40;
        private const double ZhTargetScale = 1.04;
        private const double CalligraphyCenterY = 26.5;
        private const double SubtitleCenterY = 55.5;

        private static readonly FontFamily UiFontFamily = new("Segoe UI, Microsoft YaHei UI");
        private static readonly CultureInfo InvariantCulture = CultureInfo.InvariantCulture;

        private sealed record UpdateThemePack(
            Brush InkBrush,
            Brush MutedBrush,
            Brush BadgeBgBrush,
            Pen BadgeBorderPen,
            Brush BadgeFgBrush,
            Pen EnPen,
            Pen ZhPen,
            Brush AmbientGlowBrush,
            Brush TipGlowBrush);

        private static readonly Lazy<UpdateThemePack> DarkThemePack = new(
            () => BuildThemePack(dark: true),
            LazyThreadSafetyMode.ExecutionAndPublication);

        private static readonly Lazy<UpdateThemePack> LightThemePack = new(
            () => BuildThemePack(dark: false),
            LazyThreadSafetyMode.ExecutionAndPublication);

        private static readonly Color SheenTransparent = Color.FromArgb(0, 255, 255, 255);
        private static readonly Color DarkSheenPeak = Color.FromArgb(0x66, 0xB8, 0xE2, 0xFF);
        private static readonly Color LightSheenPeak = Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF);

        private readonly record struct SampledStroke(
            Point[] Points,
            double[] CumLengths,
            double Length,
            double StartDist,
            double EndDist);

        private sealed record CalligraphySet(
            PathGeometry FullGeometry,
            Geometry WidenedClip,
            Rect ClipBounds,
            SampledStroke[] Strokes,
            double TotalVirtualLength,
            Rect BoundsInTargetPill);

        private static readonly Lazy<CalligraphySet> EnCalligraphyLazy = new(
            BuildOriginalUpdateAvailableStrokes,
            LazyThreadSafetyMode.ExecutionAndPublication);

        private static readonly Lazy<CalligraphySet> ZhCalligraphyLazy = new(
            BuildOriginalFaXianGengXinStrokes,
            LazyThreadSafetyMode.ExecutionAndPublication);

        internal static bool HasBuiltEnCalligraphyForTest => EnCalligraphyLazy.IsValueCreated;
        internal static bool HasBuiltZhCalligraphyForTest => ZhCalligraphyLazy.IsValueCreated;

        private static UpdateThemePack GetThemePack(bool isLight)
            => isLight ? LightThemePack.Value : DarkThemePack.Value;

        private static UpdateThemePack BuildThemePack(bool dark)
        {
            if (dark)
            {
                var ink = CreateFrozenBrush(Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF));
                return new UpdateThemePack(
                    InkBrush: ink,
                    MutedBrush: CreateFrozenBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF)),
                    BadgeBgBrush: CreateFrozenBrush(Color.FromArgb(0x28, 0x60, 0xA5, 0xFA)),
                    BadgeBorderPen: CreateFrozenPen(CreateFrozenBrush(Color.FromArgb(0x4E, 0x60, 0xA5, 0xFA)), 0.85),
                    BadgeFgBrush: CreateFrozenBrush(Color.FromArgb(0xFA, 0xC8, 0xE2, 0xFF)),
                    EnPen: CreateFrozenRoundPen(ink, EnStrokeThickness),
                    ZhPen: CreateFrozenRoundPen(ink, ZhStrokeThickness),
                    AmbientGlowBrush: CreateFrozenRadialGlow(
                        Color.FromArgb(0x2A, 0x60, 0xA5, 0xFA),
                        Color.FromArgb(0x10, 0x93, 0xC5, 0xFD),
                        Color.FromArgb(0x00, 0x60, 0xA5, 0xFA)),
                    TipGlowBrush: CreateFrozenRadialGlow(
                        Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF),
                        Color.FromArgb(0x55, 0x93, 0xC5, 0xFD),
                        Color.FromArgb(0x00, 0x60, 0xA5, 0xFA)));
            }

            var lightInk = CreateFrozenBrush(Color.FromArgb(0xF2, 0x1D, 0x1D, 0x1F));
            return new UpdateThemePack(
                InkBrush: lightInk,
                MutedBrush: CreateFrozenBrush(Color.FromArgb(0x94, 0x1D, 0x1D, 0x1F)),
                BadgeBgBrush: CreateFrozenBrush(Color.FromArgb(0x1C, 0x00, 0x66, 0xCC)),
                BadgeBorderPen: CreateFrozenPen(CreateFrozenBrush(Color.FromArgb(0x3D, 0x00, 0x66, 0xCC)), 0.85),
                BadgeFgBrush: CreateFrozenBrush(Color.FromArgb(0xF5, 0x00, 0x52, 0xA8)),
                EnPen: CreateFrozenRoundPen(lightInk, EnStrokeThickness),
                ZhPen: CreateFrozenRoundPen(lightInk, ZhStrokeThickness),
                AmbientGlowBrush: CreateFrozenRadialGlow(
                    Color.FromArgb(0x1E, 0x00, 0x7A, 0xFF),
                    Color.FromArgb(0x0A, 0x00, 0x7A, 0xFF),
                    Color.FromArgb(0x00, 0x00, 0x7A, 0xFF)),
                TipGlowBrush: CreateFrozenRadialGlow(
                    Color.FromArgb(0xB8, 0x00, 0x66, 0xCC),
                    Color.FromArgb(0x3C, 0x00, 0x7A, 0xFF),
                    Color.FromArgb(0x00, 0x00, 0x7A, 0xFF)));
        }

        private static Brush CreateFrozenBrush(Color color)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }

        private static Pen CreateFrozenPen(Brush brush, double thickness)
        {
            var p = new Pen(brush, thickness);
            p.Freeze();
            return p;
        }

        private static Pen CreateFrozenRoundPen(Brush brush, double thickness)
        {
            var p = new Pen(brush, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            p.Freeze();
            return p;
        }

        private static Brush CreateFrozenRadialGlow(Color inner, Color mid, Color outer)
        {
            var b = new RadialGradientBrush(
                new GradientStopCollection
                {
                    new(inner, 0.0),
                    new(mid, 0.48),
                    new(outer, 1.0),
                });
            b.Freeze();
            return b;
        }

        /// <summary>
        /// 100% 原创流畅草书「Update Available」贝塞尔路径集（约 9° 优雅前倾）：
        /// 1) 大写 U；2) 连续草书 p-d-a-t-e；3) t 轻扬横画；
        /// 4) 大写 A 骨架 + 横梁；5) 连续草书 v-a-i-l-a-b-l-e；6) i 落点。
        /// </summary>
        private static CalligraphySet BuildOriginalUpdateAvailableStrokes()
        {
            var raw = new List<(PathFigure Figure, double PauseAfter)>(8);

            void AddStroke(Point start, double pauseAfter, params (double c1x, double c1y, double c2x, double c2y, double px, double py)[] cubics)
            {
                var fig = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
                foreach (var (c1x, c1y, c2x, c2y, px, py) in cubics)
                {
                    fig.Segments.Add(new BezierSegment(
                        new Point(c1x, c1y),
                        new Point(c2x, c2y),
                        new Point(px, py),
                        isStroked: true));
                }
                raw.Add((fig, pauseAfter));
            }

            const double tinyLift = 4.5;
            const double wordLift = 16.0;

            // 1) 大写 U（X: 2..24, Y: 2..27）
            AddStroke(new Point(2.8, 6.4), tinyLift,
                (4.4, 3.6, 6.8, 2.0, 8.6, 2.2),
                (7.2, 9.6, 5.4, 17.6, 5.2, 22.4),
                (5.0, 27.0, 10.6, 28.0, 14.8, 23.6),
                (17.8, 20.4, 20.6, 11.4, 22.8, 2.4),
                (21.4, 10.2, 19.6, 18.8, 18.8, 24.4),
                (18.5, 26.6, 20.4, 27.4, 23.8, 25.8));

            // 2) 连续草书 p-d-a-t-e（X: 25..103, Y: 2..35；d/a 均沿外左上缘精确原路回绕，内腔零穿线）
            AddStroke(new Point(25.2, 21.0), tinyLift,
                // p: 起笔 → 降笔竖干 → 回提 → 圆润右肚 → 轻弹连笔至 d 左外缘
                (27.4, 17.8, 29.4, 15.0, 31.0, 13.6),
                (29.6, 20.8, 28.0, 28.2, 26.4, 35.2),
                (27.8, 29.0, 29.0, 22.8, 30.2, 17.8),
                (31.8, 13.4, 38.8, 13.4, 38.8, 19.6),
                (38.8, 24.8, 34.4, 27.2, 29.8, 25.8),
                (33.6, 27.5, 38.4, 27.4, 41.8, 24.2),

                // d: 沿左外缘上绕至顶右 → 精确原路逆时针回绕圆腹 → 舒展高干 → 落底出锋
                (42.0, 23.0, 42.2, 22.0, 42.4, 21.2),
                (43.2, 15.4, 47.6, 13.4, 52.4, 15.0),
                (47.6, 13.4, 43.2, 15.4, 42.4, 21.2),
                (41.8, 26.8, 46.8, 27.8, 50.6, 24.6),
                (52.4, 22.4, 54.4, 12.2, 57.0, 2.0),
                (55.4, 9.6, 53.6, 18.4, 52.4, 24.4),
                (52.0, 26.6, 54.2, 27.4, 58.0, 26.0),

                // a: 沿左外缘上绕至顶右 → 精确原路逆时针回绕椭圆 → 右侧落底连笔
                (58.8, 24.8, 59.2, 23.0, 59.6, 21.2),
                (60.4, 15.4, 64.8, 13.4, 69.6, 15.0),
                (64.8, 13.4, 60.4, 15.4, 59.6, 21.2),
                (59.0, 26.8, 64.0, 27.8, 67.8, 24.4),
                (69.2, 22.6, 69.8, 18.0, 70.0, 15.2),
                (69.2, 19.2, 68.6, 22.4, 68.4, 24.6),
                (68.2, 26.6, 70.4, 27.4, 74.6, 26.6),

                // t: 3/4 高度竖干 → 回落基线
                (77.6, 25.2, 80.2, 14.8, 82.0, 6.2),
                (80.6, 12.6, 79.4, 19.2, 78.6, 24.4),
                (78.2, 26.6, 80.2, 27.4, 84.4, 26.8),

                // e: 经典圆润斜椭圆环 → 柔和收锋
                (90.6, 26.4, 99.0, 22.0, 99.6, 17.6),
                (100.0, 13.8, 91.8, 13.4, 88.8, 20.6),
                (87.2, 24.8, 90.0, 27.4, 95.4, 27.0),
                (98.8, 26.8, 101.4, 25.0, 103.2, 22.8));

            // 3) t 横画（轻扬 4°）
            AddStroke(new Point(75.0, 13.0), wordLift,
                (79.0, 12.4, 83.2, 11.9, 87.0, 11.6));

            // 4) 大写 A 骨架（左斜上扬至顶峰 → 右斜落底轻挑）
            AddStroke(new Point(114.2, 27.0), tinyLift,
                (118.4, 18.8, 123.2, 10.0, 127.8, 2.2),
                (129.6, 10.2, 131.4, 18.6, 132.8, 25.2),
                (133.2, 26.8, 134.4, 27.2, 136.2, 26.4));

            // 5) 大写 A 横梁
            AddStroke(new Point(118.4, 18.4), tinyLift,
                (123.6, 17.6, 129.2, 17.0, 134.4, 16.6));

            // 6) 连续草书 v-a-i-l-a-b-l-e（X: 138..247, Y: 0.8..27.4）
            AddStroke(new Point(138.0, 16.4), tinyLift,
                // v: 柔和起肩 → 谷底 → 高挑收弧
                (139.6, 14.0, 141.2, 14.0, 141.8, 17.2),
                (142.6, 21.4, 143.0, 25.4, 144.2, 26.8),
                (146.2, 27.2, 149.4, 20.6, 151.0, 14.8),
                (151.8, 16.6, 153.8, 17.2, 156.4, 16.2),

                // a (第 1 个): 沿顶缘精确原路回绕圆腹 + 落底出锋
                (158.6, 14.0, 161.4, 13.6, 164.0, 15.0),
                (161.4, 13.6, 156.6, 14.4, 154.4, 21.2),
                (153.6, 26.6, 158.4, 27.8, 162.2, 24.4),
                (163.6, 22.6, 164.2, 18.0, 164.4, 15.2),
                (163.6, 19.2, 163.0, 22.4, 162.8, 24.6),
                (162.6, 26.6, 164.8, 27.4, 168.8, 26.6),

                // i: 细长轻竖（点在笔尾落笔）
                (171.6, 25.4, 173.8, 19.2, 175.2, 14.6),
                (174.2, 18.6, 173.2, 22.0, 172.8, 24.6),
                (172.6, 26.6, 174.6, 27.4, 178.4, 26.8),

                // l (第 1 个): 舒展通风高环
                (183.6, 26.2, 189.6, 16.2, 191.2, 4.4),
                (191.6, 1.4, 189.6, 0.4, 187.4, 0.8),
                (184.6, 1.4, 182.6, 12.6, 181.2, 23.6),
                (180.8, 26.6, 183.2, 27.4, 187.2, 26.0),

                // a (第 2 个): 沿左外缘上绕至顶右 → 精确原路逆时针回绕圆腹，内腔零穿线
                (188.0, 24.8, 188.6, 23.0, 189.0, 21.2),
                (189.8, 15.4, 194.2, 13.4, 199.0, 15.0),
                (194.2, 13.4, 189.8, 15.4, 189.0, 21.2),
                (188.4, 26.8, 193.4, 27.8, 197.2, 24.4),
                (198.6, 22.6, 199.2, 18.0, 199.4, 15.2),
                (198.6, 19.2, 198.0, 22.4, 197.8, 24.6),
                (197.6, 26.6, 199.8, 27.4, 203.8, 26.8),

                // b: 通风高环 → 下行圆腹 → 顺势右肩平挑出锋（绝不回切内腔）
                (209.0, 26.0, 214.6, 16.2, 216.2, 4.4),
                (216.6, 1.4, 214.6, 0.4, 212.4, 0.8),
                (209.6, 1.4, 207.6, 12.6, 206.2, 24.0),
                (206.0, 27.2, 213.2, 27.8, 215.8, 22.0),
                (217.2, 18.4, 215.8, 14.6, 213.4, 14.8),
                (215.0, 16.8, 217.6, 18.4, 221.2, 17.6),

                // l (第 2 个): 从 b 右肩自然扬起入高环
                (225.8, 16.4, 230.2, 10.6, 231.8, 4.4),
                (232.2, 1.4, 230.2, 0.4, 228.0, 0.8),
                (225.2, 1.4, 223.2, 12.6, 221.8, 23.6),
                (221.4, 26.6, 223.4, 27.4, 228.0, 26.8),

                // e: 压轴斜椭圆 + 优雅挑尾
                (234.0, 26.4, 242.2, 22.0, 242.8, 17.6),
                (243.2, 13.8, 235.0, 13.4, 232.0, 20.6),
                (230.4, 24.8, 233.2, 27.4, 238.4, 27.0),
                (242.0, 26.8, 244.8, 24.8, 247.0, 22.4));

            // 7) i 点（高位圆润钢笔落点，与 i 竖干保持清爽呼吸间距）
            AddStroke(new Point(175.8, 7.0), 0.0,
                (176.2, 7.0, 176.7, 7.4, 176.8, 7.9));

            return CompileCalligraphySet(raw, EnTargetScale, DarkThemePack.Value.EnPen);
        }

        /// <summary>
        /// 100% 原创 33 笔标准笔顺手写「发现更新」三次贝塞尔曲线集合：
        /// 「发」（5 笔）+ 「现」（8 笔）+ 「更」（7 笔）+ 「新」（13 笔），
        /// 与首次欢迎「你好」一致的钢笔逐笔书写节奏与轻扬横画气质。
        /// </summary>
        private static CalligraphySet BuildOriginalFaXianGengXinStrokes()
        {
            var raw = new List<(PathFigure Figure, double PauseAfter)>(33);

            void AddStroke(Point start, double pauseAfter, params (double c1x, double c1y, double c2x, double c2y, double px, double py)[] cubics)
            {
                var fig = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
                foreach (var (c1x, c1y, c2x, c2y, px, py) in cubics)
                {
                    fig.Segments.Add(new BezierSegment(
                        new Point(c1x, c1y),
                        new Point(c2x, c2y),
                        new Point(px, py),
                        isStroked: true));
                }
                raw.Add((fig, pauseAfter));
            }

            const double intraLift = 4.2;
            const double charLift = 13.0;

            // ===== 字 1：「发」（5 笔，X: 2..34, Y: 3..35）=====
            // 1. 撇折（左上起笔折向长横）
            AddStroke(new Point(10.4, 6.4), intraLift,
                (9.2, 9.8, 7.6, 12.8, 6.0, 15.0),
                (13.6, 14.4, 22.6, 13.8, 31.6, 13.2));
            // 2. 长撇
            AddStroke(new Point(18.2, 3.4), intraLift,
                (16.8, 13.6, 12.2, 24.8, 3.2, 33.6));
            // 3. 又-横撇
            AddStroke(new Point(14.4, 20.6), intraLift,
                (18.8, 20.2, 23.2, 19.8, 27.2, 19.6),
                (24.8, 25.4, 19.0, 30.8, 10.0, 34.4));
            // 4. 又-捺
            AddStroke(new Point(14.4, 22.8), intraLift,
                (19.2, 27.6, 25.6, 31.8, 33.4, 34.4));
            // 5. 右上点
            AddStroke(new Point(25.2, 5.2), charLift,
                (26.8, 6.4, 28.4, 7.8, 29.8, 9.2));

            // ===== 字 2：「现」（8 笔，X: 44..76, Y: 3..35）=====
            // 6. 王-上横
            AddStroke(new Point(44.8, 8.6), intraLift,
                (48.4, 8.2, 52.2, 7.8, 55.8, 7.5));
            // 7. 王-中横
            AddStroke(new Point(45.6, 18.2), intraLift,
                (48.6, 17.8, 51.8, 17.5, 54.8, 17.2));
            // 8. 王-中竖
            AddStroke(new Point(50.3, 8.2), intraLift,
                (50.2, 14.8, 50.1, 21.6, 50.0, 27.8));
            // 9. 王-底提
            AddStroke(new Point(44.2, 29.8), intraLift,
                (48.4, 28.4, 52.6, 26.8, 56.4, 25.0));
            // 10. 见-左竖
            AddStroke(new Point(60.2, 6.0), intraLift,
                (60.1, 11.4, 60.0, 17.0, 59.9, 22.2));
            // 11. 见-横折
            AddStroke(new Point(60.2, 6.0), intraLift,
                (64.8, 5.5, 69.2, 5.1, 72.8, 5.0),
                (72.8, 10.6, 72.7, 16.4, 72.6, 22.0));
            // 12. 见-竖撇
            AddStroke(new Point(66.2, 11.4), intraLift,
                (66.1, 16.0, 65.6, 20.6, 63.8, 24.6),
                (61.8, 28.6, 58.6, 32.0, 54.8, 34.6));
            // 13. 见-竖弯钩
            AddStroke(new Point(67.4, 22.0), charLift,
                (67.2, 26.8, 67.2, 31.6, 69.8, 33.0),
                (72.2, 33.8, 75.2, 33.6, 76.2, 29.4));

            // ===== 字 3：「更」（7 笔，X: 86..118, Y: 3..35）=====
            // 14. 顶横
            AddStroke(new Point(88.6, 5.8), intraLift,
                (96.8, 5.2, 105.6, 4.7, 114.6, 4.5));
            // 15. 曰-左竖
            AddStroke(new Point(90.4, 11.6), intraLift,
                (91.0, 15.4, 91.5, 19.2, 92.0, 23.0));
            // 16. 曰-横折
            AddStroke(new Point(90.4, 11.6), intraLift,
                (98.4, 11.0, 106.2, 10.4, 112.8, 10.2),
                (112.4, 14.4, 111.8, 18.6, 111.0, 22.8));
            // 17. 曰-中横
            AddStroke(new Point(91.4, 17.2), intraLift,
                (98.0, 16.8, 104.8, 16.4, 111.4, 16.1));
            // 18. 曰-底横
            AddStroke(new Point(92.2, 22.6), intraLift,
                (98.4, 22.2, 104.8, 21.8, 110.8, 21.6));
            // 19. 中竖撇
            AddStroke(new Point(101.6, 5.4), intraLift,
                (101.6, 11.4, 101.5, 17.4, 100.8, 22.6),
                (99.6, 27.6, 94.8, 32.0, 86.8, 34.6));
            // 20. 底捺
            AddStroke(new Point(91.6, 25.4), charLift,
                (98.8, 29.4, 107.6, 32.8, 117.4, 34.4));

            // ===== 字 4：「新」（13 笔，X: 128..164, Y: 3..35）=====
            // 21. 立-顶点
            AddStroke(new Point(135.4, 3.2), intraLift,
                (136.2, 4.4, 137.0, 5.6, 137.4, 6.8));
            // 22. 立-上横
            AddStroke(new Point(129.4, 8.6), intraLift,
                (134.0, 8.2, 138.8, 7.8, 143.6, 7.6));
            // 23. 立-左点
            AddStroke(new Point(132.4, 10.6), intraLift,
                (133.0, 12.2, 133.5, 13.8, 133.8, 15.2));
            // 24. 立-右撇
            AddStroke(new Point(140.4, 9.8), intraLift,
                (139.8, 11.8, 139.0, 13.6, 138.0, 15.2));
            // 25. 立-底横
            AddStroke(new Point(128.2, 17.2), intraLift,
                (133.6, 16.8, 139.2, 16.4, 144.6, 16.0));
            // 26. 木-横
            AddStroke(new Point(129.2, 23.2), intraLift,
                (134.0, 22.8, 139.0, 22.4, 143.8, 22.0));
            // 27. 木-竖钩
            AddStroke(new Point(136.6, 17.4), intraLift,
                (136.6, 23.0, 136.5, 29.0, 136.2, 33.8),
                (136.0, 35.4, 134.8, 34.8, 133.0, 32.8));
            // 28. 木-左撇点
            AddStroke(new Point(132.4, 26.2), intraLift,
                (131.2, 28.4, 129.8, 30.4, 128.2, 32.2));
            // 29. 木-右点
            AddStroke(new Point(140.4, 26.0), intraLift,
                (141.6, 27.6, 142.8, 29.2, 143.8, 30.8));
            // 30. 斤-顶短撇
            AddStroke(new Point(160.8, 4.4), intraLift,
                (157.6, 6.2, 153.8, 7.8, 149.8, 9.0));
            // 31. 斤-长竖撇
            AddStroke(new Point(149.6, 8.8), intraLift,
                (149.6, 14.0, 149.5, 19.2, 149.0, 24.0),
                (148.4, 27.8, 147.2, 31.0, 145.6, 33.6));
            // 32. 斤-横
            AddStroke(new Point(150.0, 16.8), intraLift,
                (154.6, 16.3, 159.4, 15.8, 163.8, 15.5));
            // 33. 斤-长竖
            AddStroke(new Point(157.6, 16.4), 0.0,
                (157.5, 22.8, 157.4, 29.2, 157.4, 35.0));

            return CompileCalligraphySet(raw, ZhTargetScale, DarkThemePack.Value.ZhPen);
        }

        /// <summary>
        /// 100% 原创流畅草书「Welcome to vX.Y.Z」动态贝塞尔路径集（约 9° 前倾）：
        /// 1) 优雅大写草书 W；2) 连笔 e-l-c-o-m-e；3) 连笔 t-o + t 横画；
        /// 4) 按版本号动态拼装手写体 v / 0-9 / . / -，自动缩放居中适配任意版本号长度。
        /// </summary>
        private static CalligraphySet BuildWelcomeVersionCalligraphy(string versionTag)
        {
            var raw = new List<(PathFigure Figure, double PauseAfter)>(16);

            void AddStroke(Point start, double pauseAfter, params (double c1x, double c1y, double c2x, double c2y, double px, double py)[] cubics)
            {
                var fig = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
                foreach (var (c1x, c1y, c2x, c2y, px, py) in cubics)
                {
                    fig.Segments.Add(new BezierSegment(
                        new Point(c1x, c1y),
                        new Point(c2x, c2y),
                        new Point(px, py),
                        isStroked: true));
                }
                raw.Add((fig, pauseAfter));
            }

            const double tinyLift = 4.5;
            const double charLift = 4.0;
            const double wordLift = 14.0;

            // 1) 大写草书 W（X: 2..31, Y: 2..27）
            AddStroke(new Point(2.4, 5.2), tinyLift,
                (4.0, 2.4, 6.2, 2.0, 7.6, 3.0),
                (6.4, 11.4, 5.8, 20.6, 6.8, 25.8),
                (7.6, 27.6, 10.6, 26.2, 13.4, 18.8),
                (14.8, 15.0, 16.2, 10.2, 17.4, 6.2),
                (16.6, 13.2, 16.4, 21.0, 17.6, 25.8),
                (18.6, 27.6, 21.8, 25.8, 24.8, 17.4),
                (26.6, 12.2, 28.4, 6.6, 30.2, 2.4));

            // 2) 连笔 e-l-c-o-m-e（X: 31..126, Y: 1.4..27.4）
            AddStroke(new Point(31.2, 22.6), wordLift,
                // e1
                (35.4, 22.0, 40.6, 19.2, 40.8, 16.4),
                (41.0, 13.8, 34.4, 13.6, 32.4, 20.4),
                (31.2, 25.0, 34.2, 27.4, 39.2, 26.8),
                (42.4, 26.4, 45.4, 23.6, 47.6, 19.6),

                // l: 舒展高环
                (50.4, 14.4, 53.2, 6.6, 53.8, 2.6),
                (54.2, 0.8, 51.0, 1.0, 49.6, 5.2),
                (47.4, 11.6, 45.8, 19.6, 45.6, 24.6),
                (45.5, 26.8, 48.0, 27.4, 51.8, 25.4),

                // c: 顶缘回绕左弧
                (54.2, 23.8, 55.2, 21.4, 56.2, 19.0),
                (57.8, 14.8, 61.6, 13.6, 65.2, 15.0),
                (61.6, 13.6, 57.6, 15.0, 56.0, 20.6),
                (54.8, 25.4, 58.6, 27.6, 63.8, 26.0),

                // o: 圆腹闭合后轻挑连笔
                (66.8, 24.8, 67.8, 22.4, 68.4, 20.4),
                (69.6, 15.2, 74.0, 13.6, 77.6, 15.6),
                (74.0, 13.6, 69.6, 15.2, 68.4, 20.4),
                (67.4, 25.8, 72.4, 27.8, 76.2, 24.4),
                (78.8, 21.8, 79.4, 17.4, 77.6, 15.6),
                (79.6, 17.6, 82.0, 18.4, 84.4, 16.4),

                // m: 三拱柔畅连笔
                (85.2, 15.2, 86.0, 14.4, 86.4, 15.6),
                (85.8, 19.4, 85.0, 23.2, 84.4, 26.4),
                (85.6, 21.4, 87.6, 14.4, 91.2, 14.4),
                (93.6, 14.4, 93.4, 19.4, 92.4, 26.4),
                (93.6, 21.4, 95.8, 14.4, 99.4, 14.4),
                (102.0, 14.4, 101.6, 20.0, 100.8, 24.8),
                (100.4, 26.8, 102.6, 27.4, 106.4, 26.4),

                // e2
                (111.6, 25.4, 118.4, 21.4, 118.8, 17.2),
                (119.2, 13.8, 112.0, 13.4, 109.6, 20.4),
                (108.2, 24.8, 111.0, 27.4, 116.0, 27.0),
                (119.2, 26.6, 121.6, 24.8, 123.4, 22.8));

            // 3) 连笔 t-o（X: 133..163, Y: 5.8..27.4）
            AddStroke(new Point(134.8, 25.8), tinyLift,
                // t 竖干
                (137.4, 22.2, 139.6, 13.4, 141.2, 6.2),
                (139.8, 12.6, 138.6, 19.2, 137.8, 24.4),
                (137.4, 26.6, 139.6, 27.4, 143.6, 26.2),
                // o
                (145.8, 25.0, 146.8, 22.6, 147.4, 20.6),
                (148.6, 15.2, 153.2, 13.6, 156.8, 15.6),
                (153.2, 13.6, 148.6, 15.2, 147.4, 20.6),
                (146.4, 25.8, 151.4, 27.8, 155.4, 24.4),
                (158.0, 21.8, 158.4, 17.2, 156.8, 15.6),
                (158.4, 17.6, 160.4, 18.0, 162.4, 16.6));

            // 4) t 横画
            AddStroke(new Point(134.2, 12.8), wordLift,
                (138.2, 12.2, 142.4, 11.7, 146.2, 11.4));

            // 5) 动态手写版本号（v1.1.1 / v2.0.0 等任意版本号，同 9° 前倾单线手写风格）
            var tag = string.IsNullOrWhiteSpace(versionTag) ? "v1.0.0" : versionTag.Trim();
            var cursorX = 174.0;
            for (var idx = 0; idx < tag.Length; idx++)
            {
                var ch = char.ToLowerInvariant(tag[idx]);
                var pause = idx == tag.Length - 1 ? 0.0 : charLift;
                cursorX += AppendHandwrittenVersionGlyph(AddStroke, cursorX, ch, pause);
            }

            var rawFigures = new PathFigureCollection(raw.Count);
            foreach (var (fig, _) in raw) rawFigures.Add(fig);
            var rawGeo = new PathGeometry(rawFigures);
            var tinyPen = new Pen(Brushes.Black, 0.01);
            tinyPen.Freeze();
            var rawBounds = rawGeo.GetRenderBounds(tinyPen);

            var maxDrawWidth = TargetPillWidth - 48.0;
            var fitScale = rawBounds.Width > 1.0
                ? Math.Min(EnTargetScale, maxDrawWidth / rawBounds.Width)
                : EnTargetScale;

            return CompileCalligraphySet(raw, fitScale, DarkThemePack.Value.EnPen);
        }

        private delegate void StrokeAdder(
            Point start,
            double pauseAfter,
            params (double c1x, double c1y, double c2x, double c2y, double px, double py)[] cubics);

        private static double AppendHandwrittenVersionGlyph(
            StrokeAdder addStroke,
            double x,
            char ch,
            double pauseAfter)
        {
            switch (ch)
            {
                case 'v':
                    addStroke(new Point(x + 1.4, 14.2), pauseAfter,
                        (x + 2.8, 19.2, x + 4.4, 24.6, x + 5.8, 26.8),
                        (x + 7.4, 24.4, x + 10.6, 17.6, x + 12.8, 13.6));
                    return 14.6;

                case '.':
                    addStroke(new Point(x + 2.0, 25.6), pauseAfter,
                        (x + 2.4, 26.1, x + 2.8, 26.4, x + 3.2, 26.2));
                    return 6.4;

                case '-':
                    addStroke(new Point(x + 1.6, 19.6), pauseAfter,
                        (x + 4.4, 19.3, x + 7.2, 19.1, x + 9.6, 19.0));
                    return 11.4;

                case '0':
                    addStroke(new Point(x + 9.4, 6.2), pauseAfter,
                        (x + 4.8, 5.4, x + 1.6, 11.4, x + 1.4, 18.2),
                        (x + 1.2, 24.8, x + 4.4, 27.6, x + 8.4, 26.6),
                        (x + 12.6, 25.4, x + 14.8, 18.8, x + 14.6, 12.4),
                        (x + 14.4, 7.6, x + 12.0, 5.8, x + 9.4, 6.2));
                    return 16.6;

                case '1':
                    addStroke(new Point(x + 2.4, 10.2), pauseAfter,
                        (x + 4.8, 8.6, x + 7.0, 6.8, x + 8.6, 5.4),
                        (x + 7.4, 12.4, x + 6.0, 19.8, x + 4.8, 26.8));
                    return 11.6;

                case '2':
                    addStroke(new Point(x + 3.0, 10.6), pauseAfter,
                        (x + 4.6, 5.8, x + 12.4, 4.6, x + 13.4, 9.8),
                        (x + 14.2, 14.2, x + 6.4, 20.4, x + 1.6, 26.6),
                        (x + 5.8, 26.4, x + 10.2, 26.4, x + 13.8, 26.2));
                    return 16.0;

                case '3':
                    addStroke(new Point(x + 3.4, 9.2), pauseAfter,
                        (x + 5.6, 5.2, x + 13.6, 5.2, x + 13.4, 10.4),
                        (x + 13.2, 13.8, x + 9.6, 15.6, x + 6.4, 16.0),
                        (x + 10.6, 15.8, x + 13.6, 18.4, x + 12.4, 22.8),
                        (x + 11.2, 27.0, x + 4.6, 28.0, x + 1.6, 24.6));
                    return 15.6;

                case '4':
                    addStroke(new Point(x + 10.8, 5.6), 3.0,
                        (x + 7.4, 10.8, x + 4.2, 15.4, x + 1.4, 19.6),
                        (x + 5.8, 19.4, x + 10.6, 19.2, x + 14.2, 19.0));
                    addStroke(new Point(x + 11.4, 6.0), pauseAfter,
                        (x + 10.4, 12.8, x + 9.2, 20.0, x + 8.2, 26.8));
                    return 16.0;

                case '5':
                    addStroke(new Point(x + 13.4, 6.2), pauseAfter,
                        (x + 10.2, 6.2, x + 7.2, 6.4, x + 4.8, 6.6),
                        (x + 4.2, 9.6, x + 3.6, 12.8, x + 3.0, 15.6),
                        (x + 6.6, 13.8, x + 13.2, 15.2, x + 12.4, 21.4),
                        (x + 11.6, 26.8, x + 4.8, 28.0, x + 1.6, 24.6));
                    return 15.6;

                case '6':
                    addStroke(new Point(x + 12.4, 6.4), pauseAfter,
                        (x + 7.8, 6.6, x + 3.2, 13.2, x + 1.8, 20.0),
                        (x + 0.8, 25.4, x + 4.8, 27.8, x + 9.0, 26.4),
                        (x + 12.8, 25.0, x + 13.2, 19.0, x + 9.8, 16.6),
                        (x + 6.8, 14.6, x + 3.2, 16.8, x + 2.0, 20.2));
                    return 15.6;

                case '7':
                    addStroke(new Point(x + 2.4, 6.6), pauseAfter,
                        (x + 6.2, 6.4, x + 10.2, 6.2, x + 13.8, 6.0),
                        (x + 10.6, 12.6, x + 7.4, 20.0, x + 5.0, 26.8));
                    return 15.4;

                case '8':
                    addStroke(new Point(x + 9.4, 15.6), pauseAfter,
                        (x + 13.4, 13.6, x + 14.2, 7.0, x + 9.6, 5.8),
                        (x + 5.4, 4.8, x + 2.8, 9.8, x + 5.6, 14.0),
                        (x + 8.4, 16.8, x + 13.0, 19.4, x + 11.6, 24.0),
                        (x + 10.2, 27.6, x + 2.4, 27.8, x + 1.8, 22.8),
                        (x + 1.2, 18.8, x + 5.6, 16.8, x + 9.4, 15.6));
                    return 15.8;

                case '9':
                    addStroke(new Point(x + 12.6, 13.0), pauseAfter,
                        (x + 11.4, 16.4, x + 6.0, 17.6, x + 3.6, 14.6),
                        (x + 1.6, 11.8, x + 3.4, 6.4, x + 8.4, 5.8),
                        (x + 13.0, 5.2, x + 14.0, 9.8, x + 12.6, 13.0),
                        (x + 10.8, 18.4, x + 8.2, 23.4, x + 5.4, 26.8));
                    return 15.8;

                default:
                    // 兜底小短连笔（如预发布字母）
                    addStroke(new Point(x + 2.0, 20.0), pauseAfter,
                        (x + 4.4, 18.0, x + 6.8, 21.0, x + 8.4, 19.4));
                    return 10.0;
            }
        }

        private static CalligraphySet CompileCalligraphySet(
            List<(PathFigure Figure, double PauseAfter)> rawStrokes,
            double scale,
            Pen measureRenderPen)
        {
            var rawFigures = new PathFigureCollection(rawStrokes.Count);
            foreach (var (fig, _) in rawStrokes) rawFigures.Add(fig);
            var rawGeo = new PathGeometry(rawFigures);
            var tinyPen = new Pen(Brushes.Black, 0.01);
            tinyPen.Freeze();
            var rawBounds = rawGeo.GetRenderBounds(tinyPen);

            var matrix = Matrix.Identity;
            matrix.Translate(-rawBounds.Left - (rawBounds.Width * 0.5), -rawBounds.Top - (rawBounds.Height * 0.5));
            matrix.Scale(scale, scale);
            matrix.Translate(TargetPillWidth * 0.5, CalligraphyCenterY);

            var fullFigures = new PathFigureCollection(rawStrokes.Count);
            var sampled = new SampledStroke[rawStrokes.Count];
            var virtualCursor = 0.0;
            const int stepsPerCubic = 32;

            for (var sIdx = 0; sIdx < rawStrokes.Count; sIdx++)
            {
                var (rawFig, pauseAfter) = rawStrokes[sIdx];
                var fullFig = new PathFigure
                {
                    StartPoint = matrix.Transform(rawFig.StartPoint),
                    IsClosed = false,
                    IsFilled = false,
                };

                var pts = new List<Point>(128);
                var cur = fullFig.StartPoint;
                pts.Add(cur);

                foreach (var seg in rawFig.Segments)
                {
                    if (seg is BezierSegment bz)
                    {
                        var p0 = cur;
                        var p1 = matrix.Transform(bz.Point1);
                        var p2 = matrix.Transform(bz.Point2);
                        var p3 = matrix.Transform(bz.Point3);
                        fullFig.Segments.Add(new BezierSegment(p1, p2, p3, isStroked: true));

                        for (var step = 1; step <= stepsPerCubic; step++)
                        {
                            var u = step / (double)stepsPerCubic;
                            var inv = 1.0 - u;
                            var inv2 = inv * inv;
                            var u2 = u * u;
                            var x = (inv2 * inv * p0.X)
                                + (3.0 * inv2 * u * p1.X)
                                + (3.0 * inv * u2 * p2.X)
                                + (u2 * u * p3.X);
                            var y = (inv2 * inv * p0.Y)
                                + (3.0 * inv2 * u * p1.Y)
                                + (3.0 * inv * u2 * p2.Y)
                                + (u2 * u * p3.Y);
                            AppendDistinctPoint(pts, new Point(x, y));
                        }

                        cur = p3;
                    }
                }

                fullFigures.Add(fullFig);

                var ptArr = pts.ToArray();
                var cum = new double[ptArr.Length];
                var acc = 0.0;
                for (var i = 1; i < ptArr.Length; i++)
                {
                    var dx = ptArr[i].X - ptArr[i - 1].X;
                    var dy = ptArr[i].Y - ptArr[i - 1].Y;
                    acc += Math.Sqrt((dx * dx) + (dy * dy));
                    cum[i] = acc;
                }

                var startDist = virtualCursor;
                var endDist = startDist + acc;
                sampled[sIdx] = new SampledStroke(ptArr, cum, acc, startDist, endDist);
                virtualCursor = endDist + pauseAfter;
            }

            var fullGeo = new PathGeometry(fullFigures);
            fullGeo.Freeze();
            var renderedBounds = fullGeo.GetRenderBounds(measureRenderPen);

            Geometry widenedClip;
            try
            {
                widenedClip = fullGeo.GetWidenedPathGeometry(measureRenderPen, 0.25, ToleranceType.Absolute);
                if (widenedClip.CanFreeze) widenedClip.Freeze();
            }
            catch
            {
                widenedClip = new RectangleGeometry(renderedBounds);
                widenedClip.Freeze();
            }

            var clipBounds = widenedClip.Bounds;
            if (clipBounds.IsEmpty) clipBounds = renderedBounds;

            return new CalligraphySet(fullGeo, widenedClip, clipBounds, sampled, virtualCursor, renderedBounds);
        }

        private static void AppendDistinctPoint(List<Point> pts, Point candidate)
        {
            if (pts.Count == 0)
            {
                pts.Add(candidate);
                return;
            }

            var last = pts[^1];
            var dx = candidate.X - last.X;
            var dy = candidate.Y - last.Y;
            if ((dx * dx) + (dy * dy) > 1e-8)
                pts.Add(candidate);
        }

        private readonly Stopwatch _clock = new();
        private DispatcherTimer? _reducedMotionHoldTimer;
        private Action? _onCompleted;
        private bool _isLightSurface;
        private UiLanguage _language = UiLanguage.En;
        private UpdateBannerMode _mode = UpdateBannerMode.UpdateAvailable;
        private string _versionTag = "v1.1.0";
        private CalligraphySet? _welcomeVersionCalligraphy;
        private string? _welcomeVersionCalligraphyTag;
        private bool _isRunning;
        private bool _reducedMotionHoldActive;
        private bool _hasActivated;
        private bool _completedFired;
        private bool _renderHooked;
        private double _elapsed;
        private double _lastRenderSec;
        private string _currentPhase = "Idle";

        private bool _textDirty = true;
        private double _cachedPpd = 1.0;
        private bool _cachedLightSurface;
        private UiLanguage _cachedLanguage;
        private UpdateBannerMode _cachedMode;
        private string _cachedVersionTag = string.Empty;
        private double _cachedWidth = TargetPillWidth;

        private FormattedText? _badgeFt;
        private FormattedText? _actionFt;
        private Rect _badgePillRect;
        private Point _badgeTextOrigin;
        private Point _actionTextOrigin;

        public ShimaUpdateView()
        {
            ClipToBounds = true;
            IsHitTestVisible = false;
            SnapsToDevicePixels = false;
            RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);

            Loaded += (_, _) => UpdateRenderHook();
            Unloaded += (_, _) => UnhookRender();
            IsVisibleChanged += (_, e) =>
            {
                if (e.NewValue is false)
                    UnhookRender();
                else
                    UpdateRenderHook();
            };
        }

        public event Action? Completed;

        public bool IsLightSurface
        {
            get => _isLightSurface;
            set
            {
                if (_isLightSurface == value) return;
                _isLightSurface = value;
                _textDirty = true;
                InvalidateVisual();
            }
        }

        public UiLanguage DisplayLanguage
        {
            get => _language;
            set
            {
                if (_language == value) return;
                _language = value;
                _textDirty = true;
                InvalidateVisual();
            }
        }

        public UpdateBannerMode Mode
        {
            get => _mode;
            set
            {
                if (_mode == value) return;
                _mode = value;
                _textDirty = true;
                InvalidateVisual();
            }
        }

        public string VersionTag
        {
            get => _versionTag;
            set
            {
                var normalized = string.IsNullOrWhiteSpace(value) ? "v1.0.0" : value.Trim();
                if (string.Equals(_versionTag, normalized, StringComparison.Ordinal)) return;
                _versionTag = normalized;
                _textDirty = true;
                InvalidateVisual();
            }
        }

        public bool IsRunning => _isRunning;
        public bool IsRenderHookedForTest => _renderHooked;
        public double ElapsedSeconds => _elapsed;
        public string CurrentPhaseForTest => _currentPhase;

        public double StrokeProgressForTest
        {
            get
            {
                if (!_hasActivated || _elapsed <= DrawStart) return 0.0;
                if (_elapsed >= DrawEnd) return 1.0;
                var u = Math.Clamp((_elapsed - DrawStart) / (DrawEnd - DrawStart), 0.0, 1.0);
                return EaseInOutSine(u);
            }
        }

        /// <summary>供单元测试缩短减少动画静态停留时长，避免真实等待 2.2s 阻塞自检。</summary>
        internal static double? ReducedMotionHoldSecondsOverrideForTest { get; set; }

        internal static Rect GetEnBoundsForTest() => EnCalligraphyLazy.Value.BoundsInTargetPill;
        internal static Rect GetZhBoundsForTest() => ZhCalligraphyLazy.Value.BoundsInTargetPill;
        internal static int GetEnStrokeCountForTest() => EnCalligraphyLazy.Value.Strokes.Length;
        internal static int GetZhStrokeCountForTest() => ZhCalligraphyLazy.Value.Strokes.Length;
        internal static Rect GetWelcomeVersionBoundsForTest(string versionTag) => BuildWelcomeVersionCalligraphy(versionTag).BoundsInTargetPill;
        internal static int GetWelcomeVersionStrokeCountForTest(string versionTag) => BuildWelcomeVersionCalligraphy(versionTag).Strokes.Length;

        public void Start(Action? onCompleted = null)
        {
            _reducedMotionHoldTimer?.Stop();
            _reducedMotionHoldActive = false;

            _onCompleted = onCompleted;
            _completedFired = false;
            _hasActivated = true;
            _isRunning = true;

            if (MotionPreferences.IsReducedMotion)
            {
                _reducedMotionHoldActive = true;
                _elapsed = ReducedMotionFinalStateTime;
                _currentPhase = ComputePhase(_elapsed);
                UnhookRender();
                StartReducedMotionHoldTimer();
                InvalidateVisual();
                return;
            }

            _elapsed = 0.0;
            _currentPhase = ComputePhase(0.0);

            if (Visibility == Visibility.Visible)
                HookRender();

            InvalidateVisual();
        }

        public void Stop()
        {
            _reducedMotionHoldTimer?.Stop();
            _reducedMotionHoldActive = false;
            _isRunning = false;
            _hasActivated = false;
            _completedFired = false;
            _onCompleted = null;
            _elapsed = 0.0;
            _currentPhase = "Idle";
            UnhookRender();
            InvalidateVisual();
        }

        private void StartReducedMotionHoldTimer()
        {
            var holdSec = ReducedMotionHoldSecondsOverrideForTest is { } ov && double.IsFinite(ov) && ov > 0.0
                ? ov
                : ReducedMotionHoldSeconds;

            if (_reducedMotionHoldTimer is null)
            {
                _reducedMotionHoldTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
                _reducedMotionHoldTimer.Tick += (_, _) =>
                {
                    _reducedMotionHoldTimer.Stop();
                    if (!_isRunning || !_reducedMotionHoldActive) return;
                    UpdateTimelineState(TotalDurationSeconds);
                    InvalidateVisual();
                };
            }

            _reducedMotionHoldTimer.Stop();
            _reducedMotionHoldTimer.Interval = TimeSpan.FromSeconds(holdSec);
            _reducedMotionHoldTimer.Start();
        }

        public void StepToTimeForTest(double elapsedSeconds)
        {
            if (!double.IsFinite(elapsedSeconds)) return;
            var clamped = elapsedSeconds < 0.0 ? 0.0 : elapsedSeconds;
            _hasActivated = true;
            UpdateTimelineState(clamped);
            InvalidateVisual();
        }

        private void UpdateTimelineState(double elapsed)
        {
            _elapsed = elapsed;
            _currentPhase = ComputePhase(elapsed);

            if (elapsed >= TotalDurationSeconds)
            {
                _reducedMotionHoldTimer?.Stop();
                _reducedMotionHoldActive = false;
                _isRunning = false;
                UnhookRender();
                FireCompletedOnce();
            }
        }

        private void FireCompletedOnce()
        {
            if (_completedFired) return;
            _completedFired = true;

            var callback = _onCompleted;
            _onCompleted = null;
            callback?.Invoke();
            Completed?.Invoke();
        }

        private string ComputePhase(double t)
        {
            if (!_hasActivated) return "Idle";
            if (t < DrawStart) return "Bloom";
            if (t < DrawEnd) return "Draw";
            if (t < DwellEnd) return "Dwell";
            if (t < ExitEnd) return "Exit";
            return "Done";
        }

        private void UpdateRenderHook()
        {
            if (_isRunning && !_reducedMotionHoldActive && Visibility == Visibility.Visible)
                HookRender();
            else
                UnhookRender();
        }

        private bool _renderingSuspended;

        internal void SetRenderingSuspended(bool suspended)
        {
            if (_renderingSuspended == suspended) return;
            _renderingSuspended = suspended;
            if (suspended) UnhookRender();
            else UpdateRenderHook();
        }

        private void HookRender()
        {
            if (_renderHooked || _renderingSuspended) return;
            _renderHooked = true;
            _lastRenderSec = 0.0;
            _clock.Restart();
            CompositionTarget.Rendering += OnCompositionTargetRendering;
        }

        private void UnhookRender()
        {
            if (!_renderHooked) return;
            _renderHooked = false;
            _clock.Stop();
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
        }

        private void OnCompositionTargetRendering(object? sender, EventArgs e)
        {
            if (!_renderHooked) return;
            if (!_isRunning || Visibility != Visibility.Visible)
            {
                UnhookRender();
                return;
            }

            if (PresentationSource.FromVisual(this) is not null && !IsVisible)
            {
                UnhookRender();
                return;
            }

            var nowSec = _clock.Elapsed.TotalSeconds;
            var dt = _lastRenderSec <= 0.0 ? DefaultFrameDt : nowSec - _lastRenderSec;
            _lastRenderSec = nowSec;
            if (!double.IsFinite(dt) || dt <= 0.0) dt = DefaultFrameDt;
            if (dt > MaxFrameDt) dt = MaxFrameDt;

            var nextElapsed = _elapsed + dt;
            if (nextElapsed >= TotalDurationSeconds)
                nextElapsed = TotalDurationSeconds;

            UpdateTimelineState(nextElapsed);
            InvalidateVisual();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            _textDirty = true;
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var w = double.IsFinite(availableSize.Width)
                ? Math.Min(TargetPillWidth, availableSize.Width)
                : TargetPillWidth;
            var h = double.IsFinite(availableSize.Height)
                ? Math.Min(TargetPillHeight, availableSize.Height)
                : TargetPillHeight;
            return new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (!_hasActivated) return;

            var t = _elapsed;
            if (t >= ExitEnd) return;

            var width = ActualWidth > 0.0 ? ActualWidth : TargetPillWidth;
            var height = ActualHeight > 0.0 ? ActualHeight : TargetPillHeight;

            var exitFactor = t >= DwellEnd
                ? EaseInOutCubic(Math.Clamp((t - DwellEnd) / (ExitEnd - DwellEnd), 0.0, 1.0))
                : 0.0;
            var globalAlpha = 1.0 - exitFactor;
            if (globalAlpha <= 0.004) return;

            // 1) 胶囊内柔和环境微光（暗/浅双适配）
            var glowIn = EaseOutCubic(Math.Clamp(t / BloomEnd, 0.0, 1.0));
            var breathe = 0.88 + (0.12 * Math.Sin(t * 2.8));
            var glowOpacity = glowIn * breathe * globalAlpha;
            if (glowOpacity > 0.004)
            {
                dc.PushOpacity(glowOpacity);
                try
                {
                    var glowBrush = GetThemePack(_isLightSurface).AmbientGlowBrush;
                    dc.DrawEllipse(glowBrush, null, new Point(width * 0.5, height * 0.44), width * 0.44, height * 0.58);
                }
                finally
                {
                    dc.Pop();
                }
            }

            var shiftX = (width - TargetPillWidth) * 0.5;
            var shiftY = ((height - TargetPillHeight) * 0.5) + Lerp(0.0, -2.2, exitFactor);
            var scale = Lerp(1.00, 0.97, exitFactor);

            var popCount = 0;
            try
            {
                if (globalAlpha < 0.999)
                {
                    dc.PushOpacity(globalAlpha);
                    popCount++;
                }

                if (Math.Abs(scale - 1.0) > 0.0002)
                {
                    var st = new ScaleTransform(scale, scale, width * 0.5, height * 0.5);
                    st.Freeze();
                    dc.PushTransform(st);
                    popCount++;
                }

                if (Math.Abs(shiftX) > 0.01 || Math.Abs(shiftY) > 0.01)
                {
                    var tt = new TranslateTransform(shiftX, shiftY);
                    tt.Freeze();
                    dc.PushTransform(tt);
                    popCount++;
                }

                // 2) 手写描边（EN 草书 "Update Available" / ZH 行楷 "发现更新"）
                if (t >= DrawStart)
                {
                    RenderCalligraphy(dc, t);
                }

                // 3) 版本徽章 + 点击查看更新副标
                if (t >= BadgeStart)
                {
                    EnsureSubtitleCache(TargetPillWidth);
                    RenderSubtitleRow(dc, t);
                }
            }
            finally
            {
                for (var i = 0; i < popCount; i++)
                    dc.Pop();
            }
        }

        private CalligraphySet GetWelcomeVersionCalligraphy()
        {
            if (_welcomeVersionCalligraphy is not null
                && string.Equals(_welcomeVersionCalligraphyTag, _versionTag, StringComparison.Ordinal))
            {
                return _welcomeVersionCalligraphy;
            }

            _welcomeVersionCalligraphyTag = _versionTag;
            _welcomeVersionCalligraphy = BuildWelcomeVersionCalligraphy(_versionTag);
            return _welcomeVersionCalligraphy;
        }

        private void RenderCalligraphy(DrawingContext dc, double t)
        {
            var theme = GetThemePack(_isLightSurface);
            CalligraphySet set;
            Pen pen;
            if (_mode == UpdateBannerMode.VersionWelcome)
            {
                set = GetWelcomeVersionCalligraphy();
                pen = theme.EnPen;
            }
            else
            {
                var isZh = _language == UiLanguage.Zh;
                set = isZh ? ZhCalligraphyLazy.Value : EnCalligraphyLazy.Value;
                pen = isZh ? theme.ZhPen : theme.EnPen;
            }

            var progress = StrokeProgressForTest;
            if (progress <= 0.0) return;

            var strokeInAlpha = t < DrawStart + 0.08
                ? Math.Clamp((t - DrawStart) / 0.08, 0.0, 1.0)
                : 1.0;

            var pushedAlpha = strokeInAlpha < 0.999;
            if (pushedAlpha) dc.PushOpacity(strokeInAlpha);
            try
            {
                if (progress >= 0.9999)
                {
                    dc.DrawGeometry(null, pen, set.FullGeometry);

                    // 完笔后 -26° 丝光斜掠（与 ShimaWelcomeView 一脉相承）
                    if (t >= SheenStart && t <= SheenEnd && !set.ClipBounds.IsEmpty)
                    {
                        var s = Math.Clamp((t - SheenStart) / (SheenEnd - SheenStart), 0.0, 1.0);
                        var sheenBrush = BuildSilkSheenBrush(set.ClipBounds, EaseInOutSine(s), _isLightSurface);
                        dc.PushClip(set.WidenedClip);
                        try
                        {
                            dc.DrawRectangle(sheenBrush, null, set.ClipBounds);
                        }
                        finally
                        {
                            dc.Pop();
                        }
                    }
                }
                else
                {
                    var partial = BuildPartialGeometry(set, progress * set.TotalVirtualLength, out var tipPoint, out var tipActive);
                    if (partial is not null)
                        dc.DrawGeometry(null, pen, partial);

                    if (tipActive)
                    {
                        var tipBrush = theme.TipGlowBrush;
                        dc.DrawEllipse(tipBrush, null, tipPoint, 5.2, 5.2);
                    }
                }
            }
            finally
            {
                if (pushedAlpha) dc.Pop();
            }
        }

        private void RenderSubtitleRow(DrawingContext dc, double t)
        {
            if (_badgeFt is null || _actionFt is null) return;

            var u = Math.Clamp((t - BadgeStart) / (BadgeEnd - BadgeStart), 0.0, 1.0);
            var eased = EaseOutCubic(u);
            var alpha = EaseOutQuad(u);
            if (alpha <= 0.004) return;

            var offsetY = Lerp(3.5, 0.0, eased);
            var pushedAlpha = alpha < 0.999;
            if (pushedAlpha) dc.PushOpacity(alpha);
            var pushedShift = Math.Abs(offsetY) > 0.01;
            if (pushedShift)
            {
                var tt = new TranslateTransform(0.0, offsetY);
                tt.Freeze();
                dc.PushTransform(tt);
            }

            try
            {
                var theme = GetThemePack(_isLightSurface);
                var pillBg = theme.BadgeBgBrush;
                var pillPen = theme.BadgeBorderPen;
                dc.DrawRoundedRectangle(pillBg, pillPen, _badgePillRect, 7.0, 7.0);
                dc.DrawText(_badgeFt, _badgeTextOrigin);
                dc.DrawText(_actionFt, _actionTextOrigin);
            }
            finally
            {
                if (pushedShift) dc.Pop();
                if (pushedAlpha) dc.Pop();
            }
        }

        private void EnsureSubtitleCache(double width)
        {
            var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (!double.IsFinite(ppd) || ppd <= 0.0) ppd = 1.0;

            if (!_textDirty
                && Math.Abs(_cachedPpd - ppd) <= 0.001
                && _cachedLightSurface == _isLightSurface
                && _cachedLanguage == _language
                && _cachedMode == _mode
                && string.Equals(_cachedVersionTag, _versionTag, StringComparison.Ordinal)
                && Math.Abs(_cachedWidth - width) <= 0.01)
            {
                return;
            }

            _cachedPpd = ppd;
            _cachedLightSurface = _isLightSurface;
            _cachedLanguage = _language;
            _cachedMode = _mode;
            _cachedVersionTag = _versionTag;
            _cachedWidth = width;

            var theme = GetThemePack(_isLightSurface);
            var badgeFg = theme.BadgeFgBrush;
            var mutedFg = theme.MutedBrush;

            var badgeTypeface = new Typeface(UiFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            var actionTypeface = new Typeface(UiFontFamily, FontStyles.Normal, FontWeights.Regular, FontStretches.Normal);

            string badgeText;
            string actionLabel;
            if (_mode == UpdateBannerMode.VersionWelcome)
            {
                badgeText = "Shima";
                actionLabel = _language == UiLanguage.Zh ? "已更新至新版本 · 点击查看详情" : "Updated · Click for what's new";
            }
            else
            {
                badgeText = _versionTag;
                actionLabel = _language == UiLanguage.Zh ? "点击查看更新" : "Click to update";
            }

            _badgeFt = new FormattedText(badgeText, InvariantCulture, FlowDirection.LeftToRight, badgeTypeface, 9.8, badgeFg, ppd);
            _actionFt = new FormattedText(actionLabel, InvariantCulture, FlowDirection.LeftToRight, actionTypeface, 10.5, mutedFg, ppd);

            const double padX = 6.5;
            const double pillH = 15.0;
            const double gap = 7.0;

            var pillW = Math.Ceiling(_badgeFt.Width + (padX * 2.0));
            var totalW = pillW + gap + _actionFt.Width;
            var startX = (width - totalW) * 0.5;
            var pillTop = SubtitleCenterY - (pillH * 0.5);

            _badgePillRect = new Rect(startX, pillTop, pillW, pillH);
            _badgeTextOrigin = new Point(startX + padX, pillTop + ((pillH - _badgeFt.Height) * 0.5) - 0.3);
            _actionTextOrigin = new Point(startX + pillW + gap, SubtitleCenterY - (_actionFt.Height * 0.5) - 0.3);

            _textDirty = false;
        }

        private static StreamGeometry? BuildPartialGeometry(
            CalligraphySet set,
            double revealedVirtualDist,
            out Point tipPoint,
            out bool tipActive)
        {
            tipPoint = default;
            tipActive = false;

            if (revealedVirtualDist <= 0.001 || set.Strokes.Length == 0)
                return null;

            var sg = new StreamGeometry();
            var anyDrawn = false;
            using (var ctx = sg.Open())
            {
                for (var s = 0; s < set.Strokes.Length; s++)
                {
                    var stroke = set.Strokes[s];
                    if (revealedVirtualDist <= stroke.StartDist || stroke.Points.Length < 2)
                        break;

                    anyDrawn = true;
                    var rawLocal = revealedVirtualDist - stroke.StartDist;
                    var isDrawingThisStroke = rawLocal < stroke.Length;
                    var localDist = Math.Min(stroke.Length, rawLocal);
                    var endPt = EmitPartialStroke(ctx, stroke.Points, stroke.CumLengths, localDist);
                    if (isDrawingThisStroke)
                    {
                        tipPoint = endPt;
                        tipActive = true;
                    }
                }
            }

            if (!anyDrawn) return null;
            sg.Freeze();
            return sg;
        }

        private static Point EmitPartialStroke(
            StreamGeometryContext ctx,
            Point[] points,
            double[] cumLengths,
            double revealedLen)
        {
            var lo = 0;
            var hi = cumLengths.Length - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) >> 1;
                if (cumLengths[mid] <= revealedLen)
                    lo = mid;
                else
                    hi = mid - 1;
            }

            ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
            for (var i = 1; i <= lo; i++)
                ctx.LineTo(points[i], isStroked: true, isSmoothJoin: true);

            var tip = points[lo];
            if (lo < points.Length - 1)
            {
                var segStartLen = cumLengths[lo];
                var segEndLen = cumLengths[lo + 1];
                var segLen = segEndLen - segStartLen;
                if (segLen > 1e-6 && revealedLen > segStartLen)
                {
                    var frac = Math.Clamp((revealedLen - segStartLen) / segLen, 0.0, 1.0);
                    var a = points[lo];
                    var b = points[lo + 1];
                    tip = new Point(a.X + ((b.X - a.X) * frac), a.Y + ((b.Y - a.Y) * frac));
                    ctx.LineTo(tip, isStroked: true, isSmoothJoin: true);
                }
            }

            return tip;
        }

        private static LinearGradientBrush BuildSilkSheenBrush(Rect bounds, double progress, bool lightSurface)
        {
            const double dirX = 0.898;
            const double dirY = -0.440;
            var cx = bounds.Left + (bounds.Width * 0.5);
            var cy = bounds.Top + (bounds.Height * 0.5);

            var halfSpan = (bounds.Width * 0.5 * dirX) + (bounds.Height * 0.5 * Math.Abs(dirY)) + 18.0;
            var bandHalf = 26.0;
            var centerDist = Lerp(-(halfSpan + bandHalf), halfSpan + bandHalf, progress);

            var startPt = new Point(cx + ((centerDist - bandHalf) * dirX), cy + ((centerDist - bandHalf) * dirY));
            var endPt = new Point(cx + ((centerDist + bandHalf) * dirX), cy + ((centerDist + bandHalf) * dirY));
            var peakColor = lightSurface ? LightSheenPeak : DarkSheenPeak;

            var brush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = startPt,
                EndPoint = endPt,
                SpreadMethod = GradientSpreadMethod.Pad,
                GradientStops =
                [
                    new GradientStop(SheenTransparent, 0.00),
                    new GradientStop(SheenTransparent, 0.20),
                    new GradientStop(peakColor, 0.50),
                    new GradientStop(SheenTransparent, 0.80),
                    new GradientStop(SheenTransparent, 1.00),
                ],
            };
            brush.Freeze();
            return brush;
        }

        private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

        private static double EaseOutQuad(double t)
        {
            var inv = 1.0 - t;
            return 1.0 - (inv * inv);
        }

        private static double EaseOutCubic(double t)
        {
            var inv = 1.0 - t;
            return 1.0 - (inv * inv * inv);
        }

        private static double EaseInOutCubic(double t) =>
            t < 0.5
                ? 4.0 * t * t * t
                : 1.0 - (Math.Pow((-2.0 * t) + 2.0, 3.0) * 0.5);

        private static double EaseInOutSine(double t) =>
            -(Math.Cos(Math.PI * t) - 1.0) * 0.5;

        protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
    }
}
