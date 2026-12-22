using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Shima.Core;
using static Shima.Core.Loc;

namespace Shima.Settings
{
    public partial class SettingsWindow
    {
        private void MountPluginSettings()
        {
            var wasExpanded = PluginSettingsHost.Children.OfType<Plugins.PluginSettings>().FirstOrDefault()?.Manage.IsExpanded;
            PluginSettingsHost.Children.Clear();
            var help = CreateHelpButton(Pick("About the Codex sample", "了解 Codex 额度样例"),
                Pick("This sample reads one local file. It never runs a separate program or accesses your Codex account. Show Plugins under Features → Right-click toolbar layout to open the card from the island.",
                    "样例只读取一个本机文件，不启动其他程序，也不访问你的 Codex 账户。在「功能 → 右键工具栏布局」中打开「插件」，即可从岛上查看卡片。"));
            var panel = new Plugins.PluginSettings(_bridge.Plugins, help);
            panel.Manage.IsExpanded = wasExpanded == true;
            PluginSettingsHost.Children.Add(panel);
        }
    }
}

namespace Shima.Plugins
{
    internal partial class PluginSettings : UserControl
    {
        private readonly PluginHost? _host;
        private bool _sync;
        private string?[] _rightIds = [];
        public PluginSettings(PluginHost? host, Button help)
        {
            InitializeComponent();
            _host = host;
            HelpHost.Content = help;
            RightLabel.Text = Pick("Right capsule", "右侧微胶囊");
            RightHint.Text = Pick("Choose one plugin. Alerts and lyrics take priority.", "可常驻一个插件。系统提醒和歌词出现时会暂时让位。");
            AutomationProperties.SetName(RightChoice, RightLabel.Text);
            InstalledLabel.Text = Pick("Installed", "已安装");
            SampleTitle.Text = QuotaSample.Name;
            AutomationProperties.SetName(EnabledSwitch, SampleTitle.Text);
            BadgeText.Text = Pick("Built-in · Read only", "内置 · 只读");
            Summary.Text = Pick("Preview how quota windows and stale data look on the island.", "用虚构数据预览额度进度条和过期状态，无需登录。");
            Manage.Header = Pick("Manage", "管理");
            Origin.Text = Pick("Source · Shima offline sample", "来源 · Shima 内置离线样例") + "  1.0.0";
            StorageWarning.Text = Pick("Local storage unavailable. Check file permissions before retrying.", "无法访问本机样例文件，请检查文件权限后重试。");
            if (SystemParameters.HighContrast)
            {
                Badge.Background = Icon.Background = SystemColors.WindowBrush;
                BadgeText.Foreground = ((TextBlock)Icon.Child).Foreground = SystemColors.WindowTextBrush;
            }
            foreach (var mode in Enum.GetValues<SampleMode>())
            {
                var button = new Button { Content = ModeName(mode), Margin = new Thickness(0, 0, 6, 6), Tag = mode };
                button.SetResourceReference(StyleProperty, "CompactPillButton");
                AutomationProperties.SetName(button, Pick("Load ", "载入") + ModeName(mode));
                button.Click += (_, _) => _host?.ShowSample(mode);
                Samples.Children.Add(button);
            }
            Loaded += (_, _) =>
            {
                if (_host is not null) _host.Updated += Refresh;
                Refresh();
            };
            Unloaded += (_, _) => { if (_host is not null) _host.Updated -= Refresh; };
            Refresh();
        }

        private static string ModeName(SampleMode mode) => mode switch
        {
            SampleMode.Single => Pick("One window", "单窗口"),
            SampleMode.Dual => Pick("Two windows", "双窗口"),
            SampleMode.Missing => Pick("Missing", "缺失值"),
            _ => Pick("Stale", "过期")
        };

        private void Refresh()
        {
            _sync = true;
            try
            {
                var store = _host?.Store;
                var view = store?.Find(QuotaSample.Id);
                var enabled = view is not null;
                var choices = store?.Enabled ?? [];
                var ids = choices.Select(x => x.Id).Prepend(null).ToArray();
                if (!_rightIds.SequenceEqual(ids))
                {
                    _rightIds = ids;
                    RightChoice.ItemsSource = choices.Select(x => x.Name).Prepend(Pick("None", "无")).ToArray();
                }
                RightChoice.SelectedIndex = Array.IndexOf(_rightIds, store?.RightId);
                RightChoice.IsEnabled = choices.Count > 0;
                EnabledSwitch.IsEnabled = _host is not null;
                EnabledSwitch.IsChecked = enabled;
                Samples.IsEnabled = enabled;
                StorageWarning.Visibility = _host?.StorageError == true ? Visibility.Visible : Visibility.Collapsed;
                State.Text = view switch
                {
                    null => Pick("Disabled", "已停用"),
                    { Freshness: PluginFreshness.Fresh } => Pick("Snapshot available", "快照有效"),
                    { Freshness: PluginFreshness.Stale } => Pick("Stale · Right capsule hidden", "快照已过期，已撤下微胶囊"),
                    { LastObservedAt: null } => Pick("Waiting for a valid snapshot", "等待有效快照"),
                    _ => Pick("Expired · Values cleared", "快照已失效，已清除数值")
                };
                UpdatedAt.Text = Pick("Last updated · ", "上次更新 · ") +
                    (view?.LastObservedAt?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "—");
                ModeLabel.Text = enabled ? Pick("Sample · ", "切换样例 · ") + ModeName(_host!.Mode)
                    : Pick("Enable to try a sample", "启用后可切换样例");
            }
            finally { _sync = false; }
        }

        private void Toggle(object sender, RoutedEventArgs e)
        {
            if (!_sync) _host?.SetEnabled(EnabledSwitch.IsChecked == true);
        }

        private void RightChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_sync && RightChoice.SelectedIndex >= 0) _host?.ChooseRight(_rightIds[RightChoice.SelectedIndex]);
        }
    }
}
