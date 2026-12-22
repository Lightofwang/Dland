using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Shima.Core;

namespace Shima.Settings;

public partial class SettingsWindow
{
    // Observe the system setting while this window stays open.
    public static readonly DependencyProperty HighContrastModeProperty =
        DependencyProperty.Register(nameof(HighContrastMode), typeof(bool), typeof(SettingsWindow),
            new PropertyMetadata(false, (d, _) => ((SettingsWindow)d).CloseHelp()));

    public bool HighContrastMode => (bool)GetValue(HighContrastModeProperty);

    private static readonly SettingsNavigationTarget[] NavigationPages =
    [
        SettingsNavigationTarget.General, SettingsNavigationTarget.Features, SettingsNavigationTarget.Music,
        SettingsNavigationTarget.Plugins, SettingsNavigationTarget.About
    ];

    private int _navigationGeneration;
    private int _locationGeneration;
    private Popup? _helpPopup;

    private void UpdateResetButton()
    {
        var features = NavigationPages[_activeTab] == SettingsNavigationTarget.Features;
        ResetPageButton.Visibility = SectionForTab(_activeTab) is null ? Visibility.Collapsed : Visibility.Visible;
        ResetPageButtonText.Text = features
            ? Loc.Pick("Reset switches", "重置功能开关")
            : Loc.Settings.ResetPageButton;
        AutomationProperties.SetName(ResetPageButton, ResetPageButtonText.Text);
        AutomationProperties.SetHelpText(ResetPageButton, features
            ? Loc.Pick("Keep the weather location and plugin permissions.", "保留天气位置与插件授权。")
            : Loc.Pick("Restore settings on the current page to defaults", "将当前页面的设置恢复为默认值"));
    }

    private void LocalizeDrawers()
    {
        CloseHelp();
        var tune = Loc.Pick("Fine-tune", "微调");
        WeatherDrawer.Header = Loc.Pick("Location", "位置");
        ClearWeatherButton.Content = Loc.Pick("Clear weather location", "清除天气位置");
        AgyDrawer.Header = Loc.Pick("Manage", "管理");
        RetentionDrawer.Header = tune;
        SystemDrawer.Header = Loc.Pick("System alerts", "系统弹窗");
        ToolbarDrawer.Header = Loc.Pick("Right-click toolbar layout", "右键工具栏布局");
        TimingDrawer.Header = Loc.Settings.LyricTimingEntry;
        SourcesDrawer.Header = Loc.Pick("Lyric sources and playback · Fine-tune", "词库与播放选项 · 微调");
        UpdateDrawer.Header = tune;
        DataDrawer.Header = Loc.Pick("Clear data, back up or reset", "数据清理与备份 / 恢复默认");
        ConfigureHelpButton(BrowserHelp,
            Loc.Pick("About ignoring browser playback", "了解忽略浏览器播放"),
            Loc.Pick("Applies to Chrome, Edge, Firefox, Brave, Opera and Vivaldi.",
                "适用于 Chrome、Edge、Firefox、Brave、Opera 和 Vivaldi。"));
        ConfigureHelpButton(BackupHelp,
            Loc.Pick("About shared settings", "了解分享副本"),
            Loc.Pick("Backups can include your location, display ID, account aliases and hidden accounts. A sharing copy removes these. Neither includes plugin permissions.",
                "备份可能包含坐标、地区、显示器标识、账号别名与隐藏账号。分享副本会移除这些信息。两种文件均不包含插件授权。"));
        if (IsLoaded) MountPluginSettings();
    }

    private Button CreateHelpButton(string accessibleName, string text)
    {
        var anchor = new Button { Style = (Style)FindResource("TextHelp") };
        ConfigureHelpButton(anchor, accessibleName, text);
        return anchor;
    }

    private void ConfigureHelpButton(Button anchor, string accessibleName, string text)
    {
        AutomationProperties.SetName(anchor, accessibleName);
        AutomationProperties.SetHelpText(anchor, text);
        anchor.Click -= OnHelpClick;
        anchor.Click += OnHelpClick;
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        var anchor = (Button)sender;
        var text = AutomationProperties.GetHelpText(anchor);
        var same = _helpPopup?.PlacementTarget == anchor;
        CloseHelp();
        if (same) return;

        var highContrast = HighContrastMode;
        var popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            AllowsTransparency = true,
            StaysOpen = false,
            MaxWidth = 280,
            Focusable = false,
            Child = new Border
            {
                MaxWidth = 280,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 9, 12, 9),
                BorderBrush = highContrast ? SystemColors.WindowTextBrush : new SolidColorBrush(Color.FromRgb(223, 220, 208)),
                Background = highContrast ? SystemColors.WindowBrush : new SolidColorBrush(Color.FromRgb(250, 249, 245)),
                Child = new TextBlock
                {
                    Text = text,
                    FontFamily = ResolveUiFont(),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = highContrast ? SystemColors.WindowTextBrush : new SolidColorBrush(Color.FromRgb(20, 20, 19))
                }
            }
        };
        popup.PopupAnimation = (PopupAnimation)FindResource("SettingsPopupAnimation");
        popup.Closed += (_, _) =>
        {
            if (_helpPopup == popup)
            {
                _helpPopup = null;
                anchor.Tag = null;
            }
        };
        _helpPopup = popup;
        anchor.Tag = "Open";
        popup.IsOpen = true;
    }

    // Popup content may own keyboard focus, including in nested plugin views.
    private static ComboBox? FindOpenCombo(DependencyObject root)
    {
        if (root is ComboBox combo) return combo.IsDropDownOpen ? combo : null;
        foreach (var child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject element && FindOpenCombo(element) is { } open) return open;
        return null;
    }

    private bool CloseHelp(bool restoreFocus = false)
    {
        if (_helpPopup is not { } popup) return false;
        _helpPopup = null;
        popup.IsOpen = false;
        if (popup.PlacementTarget is Button anchor)
        {
            anchor.Tag = null;
            if (restoreFocus) anchor.Focus();
        }
        return true;
    }
}
