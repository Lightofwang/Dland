using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Shima.Core;
using Shima.Plugins;
using Shima.Settings;
using static PluginProbe.Program;

namespace PluginProbe;

internal static class SettingsTests
{
    public static void Run(string root)
    {
        foreach (var background in new[] { "#FAF9F5", "#F6F4EC", "#F3F0E6", "#EFECE2" })
        {
            var ratio = (Luminance(background) + .05) / (Luminance("#69675F") + .05);
            Check(ratio >= 4.5, $"Contrast on {background} = {ratio:F2}:1");
        }
        using var plugins = new PluginHost(Dispatcher.CurrentDispatcher, root);
        plugins.Start();
        var cfg = new AppConfig
        {
            Language = UiLanguage.Zh, WeatherEnabled = true, MediaEnabled = true, LyricsEnabled = true,
            PersistencePathOverride = Path.Combine(root, "config.json")
        };
        var bridge = new SettingsBridge
        {
            Config = cfg, Plugins = plugins, ToggleExpanded = () => { }, Exit = () => { },
            SetDotMode = v => cfg.DotMode = v, SetPulse = v => cfg.PulseEnabled = v,
            SetAirPodsEarDetection = v => cfg.AirPodsEarDetection = v, SetLyrics = v => cfg.LyricsEnabled = v,
            SetLyricTranslation = v => cfg.LyricTranslation = v, SetLyricOffset = v => cfg.LyricOffsetMs = v,
            SetWeather = v => cfg.WeatherEnabled = v,
            SetLocation = (lat, lon, region) => (cfg.Latitude, cfg.Longitude, cfg.WeatherRegion) = (lat, lon, region),
            HotkeyLabel = _ => null, SetHotkey = (_, spec) => spec, SubscribeHotkeyFired = _ => { },
            UnsubscribeHotkeyFired = _ => { }, SetAutoStart = _ => true, AutoStartEnabled = () => false,
            SetStartMenu = _ => true, StartMenuRegistered = () => false, OpenConfigFolder = () => { },
            Providers = [new ProviderToggle("power", "Power", _ => { })],
        };
        Check(bridge.ToolbarItems.Count == 8 && bridge.ToolbarItems[^1].ProviderId == "plugins" &&
            46 * bridge.ToolbarItems.Count + 4 == 372, "Toolbar fallback lists eight entries / 372 DIP");
        Check(!bridge.ToolbarItems[^1].IsVisibleInToolbar, "Plugin toolbar entry defaults off");
        var win = Navigate(SettingsNavigationTarget.About);
        Check(win.ActiveTabIndex == 4 && win.UpdateCheckButton.IsKeyboardFocused, "First open to About");
        Check(ReferenceEquals(win, Navigate(SettingsNavigationTarget.FeaturesWeather)), "Existing window reused");
        CheckWeather(win, "Reactivation to weather");
        win.Close();
        Drain();
        win = Navigate(SettingsNavigationTarget.FeaturesWeather);
        try
        {
            CheckWeather(win, "First open to weather");
            Console.WriteLine($"Display scale {VisualTreeHelper.GetDpi(win).DpiScaleX:P0}, OS high contrast {SystemParameters.HighContrast}");
            Save(win.RenderRoot, "weather-zh");
            Check(ReferenceEquals(win, Navigate(SettingsNavigationTarget.About)) && win.ActiveTabIndex == 4 &&
                win.UpdateCheckButton.IsKeyboardFocused, "Reactivation to About");
            Check(!win.DataDrawer.IsExpanded && !win.ResetAllButton.IsVisible, "Restore defaults kept collapsed");
            cfg.Latitude = 12.3;
            cfg.Longitude = 54.3;
            cfg.WeatherRegion = "fixture";
            Check(bridge.TryClearWeatherLocation() && cfg.Latitude is null && cfg.Longitude is null &&
                cfg.WeatherRegion is null && cfg.WeatherEnabled, "Clear location preserves weather switch");
            win.SelectTabForTest(1);
            win.WeatherDrawer.IsExpanded = false;
            win.ContentScroll.ScrollToTop();
            Drain();
            Save(win.RenderRoot, "features-zh");
            Check(!win.HotkeysDrawer.IsExpanded, "Shortcuts drawer starts closed");
            Navigate(SettingsNavigationTarget.Shortcuts);
            Check(win.ActiveTabIndex == 1 && win.HotkeysDrawer.IsExpanded && win.ExpandHotkeyBox.IsVisible,
                "Shortcuts live under Features");
            win.ContentScroll.ScrollToBottom();
            Drain();
            Save(win.RenderRoot, "shortcuts-zh");
            win.SelectTabForTest(2);
            Check(!win.TimingDrawer.IsExpanded && !win.SourcesDrawer.IsExpanded, "Advanced music options start closed");
            Drain();
            Save(win.RenderRoot, "music-zh");
            win.TimingDrawer.IsExpanded = true;
            Drain();
            Until(() => Math.Abs(win.PageShift.Y) < .1 && win.ContentScroll.VerticalOffset > 0,
                "Expanded timing drawer reaches scroll anchor");
            Save(win.RenderRoot, "timing-zh");

            Navigate(SettingsNavigationTarget.Plugins);
            PluginSettings Panel() => (PluginSettings)win.PluginSettingsHost.Children[0];
            var page = Panel();
            Check(!page.Manage.IsExpanded && !page.EnabledSwitch.IsChecked!.Value && !win.ResetPageButton.IsVisible,
                "Plugin defaults are off, managed separately");
            var help = (Button)page.HelpHost.Content;
            Check(help.ActualWidth == 28 && help.ActualHeight == 28 &&
                AutomationProperties.GetName(help).Length > 1, "Named 28 DIP target");
            help.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(help.Tag is "Open" && !plugins.Enabled, "Help does not toggle plugin");
            Escape(win);
            Check(help.Tag is null && help.IsKeyboardFocused && !win.IsClosedForTest, "Esc dismisses help and returns focus");
            page.EnabledSwitch.IsChecked = true;
            Until(() => plugins.Store.Enabled.FirstOrDefault()?.Snapshot is not null, "Master switch enables local sample");
            page.RightChoice.SelectedIndex = 1;
            Check(plugins.Store.RightId == QuotaSample.Id, "Settings selects right capsule");
            page.Manage.IsExpanded = true;
            Drain();
            Save(win.RenderRoot, "plugins-zh");
            cfg.Language = UiLanguage.En;
            Loc.SetLanguage(UiLanguage.En);
            Drain();
            page = Panel();
            Check(page.SampleTitle.Text.Contains("sample") && page.Manage.IsExpanded, "English labels preserve drawer state");
            win.Width = 640;
            win.Height = 480;
            Drain();
            win.UpdateLayout();
            Check(win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 1 &&
                page.Samples.ActualWidth > 0 && win.NavAbout.ActualHeight > 0, "Small window width and controls");
            Save(win.RenderRoot, "plugins-en-small");
            win.SetValue(SettingsWindow.HighContrastModeProperty, true);
            Drain();
            help = (Button)page.HelpHost.Content;
            help.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(help.Tag is "Open" && win.HighContrastMode, "High contrast help branch");
            Escape(win);
            Save(win.RenderRoot, "plugins-en-contrast");
            win.SetValue(SettingsWindow.HighContrastModeProperty, false);
            page.RightChoice.IsDropDownOpen = true;
            Escape(win);
            Check(!page.RightChoice.IsDropDownOpen && !win.IsClosedForTest, "Esc closes dropdown first");
            win.SetFullScreenForTest(true, new Rect(0, 0, 810, 668));
            Escape(win);
            Check(!win.IsFullScreen && !win.IsClosedForTest, "Esc exits fullscreen next");
            page.EnabledSwitch.IsChecked = false;
            Check(!plugins.Enabled && plugins.Store.RightId is null, "Master switch removes slot");
            Escape(win);
            Check(win.IsClosedForTest, "Final Esc closes settings");
        }
        finally { if (!win.IsClosedForTest) win.Close(); }

        SettingsWindow Navigate(SettingsNavigationTarget target)
        {
            SettingsWindowHost.Show(bridge, target);
            Drain();
            var window = Application.Current.Windows.OfType<SettingsWindow>().Single();
            window.UpdateLayout();
            Drain();
            return window;
        }
    }

    private static double Luminance(string rgb)
    {
        var color = (Color)ColorConverter.ConvertFromString(rgb);
        return .2126 * color.ScR + .7152 * color.ScG + .0722 * color.ScB;
    }

    private static void CheckWeather(SettingsWindow win, string label)
    {
        var offset = win.WeatherBox.TranslatePoint(new Point(), win.ContentScroll).Y;
        Check(win.ActiveTabIndex == 1 && win.WeatherDrawer.IsExpanded && win.WeatherBox.IsKeyboardFocused &&
            offset >= -1 && offset < win.ContentScroll.ActualHeight, $"{label} (offset {offset:F1})");
    }

    private static void Escape(Window win)
    {
        win.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Drain();
    }
}
