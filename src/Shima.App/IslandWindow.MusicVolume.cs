using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shima.Core;

namespace Shima;

public partial class IslandWindow
{
    private sealed record VolumeStrip(Control Host, Button Mute, Slider Level, TextBlock Percent);
    private VolumeStrip[] _volumeStrips = [];
    private MusicVolumeService? _musicVolumeService;
    private MusicVolumeState? _musicVolumeState;
    private bool _musicVolumeActive;
    private bool _renderingVolume;
    private long _lastVolumeRequest;
    private Slider? _draggingVolume;

    private void WireMusicVolume()
    {
        _volumeStrips = [WireStrip(MusicVolume), WireStrip(RecentMusicVolume), WireStrip(EmptyMusicVolume)];
        RenderMusicVolume(null);
    }

    private VolumeStrip WireStrip(Control host)
    {
        host.ApplyTemplate();
        var mute = (Button)host.Template.FindName("Mute", host);
        var level = (Slider)host.Template.FindName("Level", host);
        var percent = (TextBlock)host.Template.FindName("Percent", host);
        mute.Click += (_, e) =>
        {
            e.Handled = true;
            if (_musicVolumeState is { } state && _musicVolumeService is { } service)
            {
                _lastVolumeRequest = service.Request(muted: !state.Muted);
                RenderMusicVolume(state with { Muted = !state.Muted });
            }
        };
        level.ValueChanged += (_, _) =>
        {
            if (_renderingVolume || _musicVolumeState is not { } state || _musicVolumeService is not { } service)
                return;
            var value = (int)Math.Round(level.Value);
            bool? unmute = value > 0 && state.Muted ? false : null;
            _lastVolumeRequest = service.Request(value, unmute);
            RenderMusicVolume(new(value, unmute ?? state.Muted));
        };

        // 鼠标从轨道任意位置按下均可继续拖动，移出卡片后仍把松开事件交还给本控件。
        level.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (!level.CaptureMouse()) return;
            _draggingVolume = level;
            _collapseTimer.Stop();
            UpdateFromPointer(e);
        };
        level.MouseMove += (_, e) =>
        {
            if (level.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
                UpdateFromPointer(e);
        };
        level.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!level.IsMouseCaptured) return;
            UpdateFromPointer(e);
            level.ReleaseMouseCapture();
        };
        level.LostMouseCapture += (_, _) =>
        {
            if (_draggingVolume == level)
            {
                _draggingVolume = null;
                if (_expanded && !IsInteractionPreventingAutoCollapse())
                    ScheduleAutoCollapse(LeaveCollapseDelay);
            }
        };
        host.MouseWheel += (_, e) =>
        {
            e.Handled = true;
            if (level.IsEnabled)
                level.Value = Math.Clamp(level.Value + 2 * Math.Sign(e.Delta), 0, 100);
        };
        host.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_musicVolumeState is null) _musicVolumeService?.Request();
        };
        return new(host, mute, level, percent);

        void UpdateFromPointer(MouseEventArgs e)
        {
            // 轨道的有效行程是两个端点处圆形滑块中心之间的距离。
            var x = e.GetPosition(level).X;
            level.Value = Math.Round(Math.Clamp((x - 5) / Math.Max(1, level.ActualWidth - 10), 0, 1) * 100);
        }
    }

    private void SyncMusicVolume(bool active, bool rebind = false)
    {
        if (_musicVolumeActive == active && !rebind) return;
        _musicVolumeActive = active;
        _draggingVolume?.ReleaseMouseCapture();
        _musicVolumeService?.Dispose();
        _musicVolumeService = null;
        RenderMusicVolume(null);
        if (!active || _isClosed || _audioDevice?.CreateMusicVolume() is not { } service) return;

        _musicVolumeService = service;
        service.Changed += (state, version) =>
        {
            if (_isClosed || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed || service != _musicVolumeService || version < _lastVolumeRequest) return;
                RenderMusicVolume(state);
            });
        };
        _lastVolumeRequest = service.Request();
    }

    private void RenderMusicVolume(MusicVolumeState? snapshot)
    {
        _musicVolumeState = snapshot;
        var state = snapshot.GetValueOrDefault();
        var available = snapshot.HasValue;
        var systemVolume = Loc.IsZh ? "系统输出音量" : "System output volume";
        var action = state.Muted
            ? (Loc.IsZh ? "取消静音" : "Unmute")
            : (Loc.IsZh ? "静音" : "Mute");
        var glyph = state.Muted ? "\uE74F" : state.Percent switch
        {
            0 => "\uE992", < 34 => "\uE993", < 67 => "\uE994", _ => "\uE995",
        };

        _renderingVolume = true;
        try
        {
            foreach (var strip in _volumeStrips)
            {
                strip.Host.ToolTip = available ? null :
                    (Loc.IsZh ? "系统音量不可用，点击重试" : "Volume unavailable. Click to retry.");
                strip.Host.Opacity = available ? 1 : 0.48;
                strip.Level.IsEnabled = strip.Mute.IsEnabled = available;
                strip.Mute.Content = glyph;
                strip.Mute.ToolTip = action;
                AutomationProperties.SetName(strip.Mute, action);
                strip.Level.ToolTip = systemVolume;
                AutomationProperties.SetName(strip.Level, systemVolume);
                strip.Level.Opacity = state.Muted ? 0.48 : 1;
                strip.Level.Value = state.Percent;
                strip.Percent.Text = available ? $"{state.Percent}%" : "—";
            }
        }
        finally { _renderingVolume = false; }
    }

    private void ApplyMusicVolumeColors(Brush foreground)
    {
        foreach (var strip in _volumeStrips)
        {
            strip.Host.Foreground = foreground;
            strip.Host.Background = ThemeTrackBrush;
        }
    }
}
