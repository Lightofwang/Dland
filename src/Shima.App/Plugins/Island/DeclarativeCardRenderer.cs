using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Shima.Core;

namespace Shima.Plugins;

/// <summary>Only validated data reaches this visual tree. No markup, URLs or plugin-supplied styles.</summary>
internal sealed class DeclarativeCardRenderer : ScrollViewer
{
    private readonly Action<string> _choose;
    private readonly Action<string> _retry;
    private readonly WrapPanel _tabs = new();
    private readonly StackPanel _rows = new();
    private readonly TextBlock _source = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _age = new() { FontSize = 12 };
    private readonly StackPanel _footer = new() { Margin = new Thickness(0, 10, 0, 0) };
    private (string Id, string Name)[] _entries = [];
    private string? _selected;
    private string? _package;
    private bool _reset;
    private UiLanguage? _language;
    public bool Light { get; private set; }

    public DeclarativeCardRenderer(Action<string> choose, Action<string> retry)
    {
        _choose = choose;
        _retry = retry;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        PanningMode = PanningMode.VerticalOnly;
        Content = new StackPanel { Children = { _tabs, _rows, _footer } };
    }

    private static readonly DependencyProperty WheelOffsetProperty = DependencyProperty.Register(
        "WheelOffset", typeof(double), typeof(DeclarativeCardRenderer),
        new PropertyMetadata(0d, (o, e) => ((ScrollViewer)o).ScrollToVerticalOffset((double)e.NewValue!)));

    private double _goal;
    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (ScrollableHeight <= 0) return;
        e.Handled = true;
        _goal = Math.Clamp((HasAnimatedProperties ? _goal : VerticalOffset) - e.Delta * 0.45, 0, ScrollableHeight);
        if (MotionPreferences.IsReducedMotion)
        {
            BeginAnimation(WheelOffsetProperty, null);
            ScrollToVerticalOffset(_goal);
            return;
        }
        var animation = new DoubleAnimation(VerticalOffset, _goal, TimeSpan.FromMilliseconds(150))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        SetValue(WheelOffsetProperty, _goal);
        BeginAnimation(WheelOffsetProperty, animation);
    }

    public void ScrollToHomeIfChanged()
    {
        if (!_reset) return;
        _reset = false;
        BeginAnimation(WheelOffsetProperty, null);
        SetValue(WheelOffsetProperty, 0d);
        ScrollToHome();
    }

    public static Brush Tone(string? tone, bool light) => tone switch
    {
        "ok" => light ? Brushes.DarkGreen : Brushes.MediumAquamarine,
        "warning" or "warn" => light ? Brushes.SaddleBrown : Brushes.Khaki,
        "error" or "critical" or "danger" => light ? Brushes.Firebrick : Brushes.LightSalmon,
        _ => light ? Brushes.DarkSlateBlue : Brushes.LightSkyBlue
    };

    private Brush Muted => Light ? Brushes.DimGray : Brushes.Silver;
    private TextBlock Label(string? text, double size = 12, bool muted = false) =>
        new() { Text = text ?? "", TextWrapping = TextWrapping.Wrap, FontSize = size,
            Foreground = muted ? Muted : Foreground, VerticalAlignment = VerticalAlignment.Center };

    private Button Command(string title, string id, Action<string> action, bool selected = false)
    {
        var button = new Button
        {
            Content = Label(title), MaxWidth = 320, Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 3, 6, 3), Cursor = Cursors.Hand,
            Background = selected ? (Light ? Brushes.LightGray : Brushes.DarkSlateGray) : Brushes.Transparent,
            BorderThickness = new Thickness(1), BorderBrush = Muted
        };
        button.Click += (_, e) => { e.Handled = true; action(id); };
        return button;
    }

    public void Update(PluginView view, IReadOnlyList<PluginView> enabled, bool light)
    {
        var changed = _language != Loc.Current || Light != light || _selected != view.Id || _package != view.PackageDirectory;
        _reset |= _selected != view.Id;
        Light = light;
        _language = Loc.Current;
        Foreground = light ? Brushes.Black : Brushes.WhiteSmoke;
        _selected = view.Id;
        _package = view.PackageDirectory;
        var entries = enabled.Select(x => (x.Id, x.Name)).ToArray();
        if (changed || !_entries.SequenceEqual(entries))
        {
            _entries = entries;
            _tabs.Children.Clear();
            if (entries.Length > 1)
                foreach (var entry in entries)
                    _tabs.Children.Add(Command(entry.Name, entry.Id, _choose, entry.Id == view.Id));
        }

        var sample = view.Freshness == PluginFreshness.Expired ? null : view.Snapshot;
        var stale = view.Freshness != PluginFreshness.Fresh;
        _rows.Opacity = stale ? 0.65 : 1;
        var index = 0;
        if (sample is { Blocks.Length: > 0 })
        {
            foreach (var block in sample.Blocks) Patch(index++, block, changed);
        }
        else Patch(index++, new PluginText(sample?.Summary ?? Loc.Pick("No current data", "暂无有效数据"), false), changed);
        while (_rows.Children.Count > index) _rows.Children.RemoveAt(index);

        var time = (view.LastObservedAt ?? view.Snapshot?.ObservedAt)?.ToLocalTime().ToString("g");
        _age.Text = stale && time != null ? Loc.Pick($"Last updated {time}", $"上次更新于 {time}") : "";
        _age.Visibility = _age.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _age.Foreground = _source.Foreground = Muted;
        _source.Text = $"{view.Name}  ·  {view.Source}";
        if (changed || _footer.Children.Count != (stale ? 3 : 2))
        {
            _footer.Children.Clear();
            _footer.Children.Add(_age);
            if (stale) _footer.Children.Add(Command(Loc.Pick("Check again", "重新检查"), view.Id, _retry));
            _footer.Children.Add(_source);
        }
    }

    private void Patch(int i, PluginBlock block, bool force)
    {
        if (i < _rows.Children.Count)
        {
            var row = (FrameworkElement)_rows.Children[i];
            if (!force && Equals(row.Tag, block)) return;
            if (!force && row is ProgressRow progress && block is PluginProgress value)
            {
                progress.Update(value, Light);
                return;
            }
            _rows.Children.RemoveAt(i);
        }
        FrameworkElement element = block switch
        {
            PluginHeader heading => Header(heading),
            PluginProgress p => new ProgressRow(p, Light),
            PluginText text => Label(text.Content, 12, text.Muted),
            PluginActions actions when actions.Items.Any(a => a.Id == "refresh") =>
                Command(Loc.Pick("Refresh", "立即刷新"), _selected!, _retry),
            _ => throw new InvalidOperationException("Unsupported validated block.")
        };
        element.Tag = block;
        element.Margin = new Thickness(0, i == 0 ? 0 : 10, 4, 0);
        _rows.Children.Insert(i, element);
    }

    private DockPanel Header(PluginHeader header)
    {
        var panel = new DockPanel();
        if (header.Icon is { } icon)
        {
            if (icon is "gauge" or "clock" or "info")
            {
                var glyph = Label(icon switch { "gauge" => "\uE9D9", "clock" => "\uE823", _ => "\uE946" }, 18);
                glyph.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                glyph.Margin = new Thickness(0, 0, 10, 0);
                panel.Children.Add(glyph);
            }
            else if (_package is not null && PluginIconLoader.LoadPng(_package, icon) is { } png)
                panel.Children.Add(new Image { Source = png, Height = 18, Width = 18, Margin = new Thickness(0, 0, 10, 0) });
        }
        if (header.Badge is { } badge)
        {
            var label = Label(badge.Text);
            label.Foreground = Tone(badge.Tone, Light);
            label.MaxWidth = 100;
            DockPanel.SetDock(label, Dock.Right);
            panel.Children.Add(label);
        }
        var title = Label(header.Title, 15);
        title.FontWeight = FontWeights.SemiBold;
        var stack = new StackPanel { Children = { title } };
        if (header.Subtitle is not null) stack.Children.Add(Label(header.Subtitle, 11, true));
        panel.Children.Add(stack);
        return panel;
    }

    internal sealed class ProgressRow : StackPanel
    {
        private readonly TextBlock _label = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _caption = new() { FontSize = 12, MaxWidth = 220, TextWrapping = TextWrapping.Wrap };
        internal readonly ProgressBar Bar = new() { Minimum = 0, Maximum = 1, Height = 5,
            BorderThickness = new Thickness(0), Margin = new Thickness(0, 5, 0, 0) };

        public ProgressRow(PluginProgress value, bool light)
        {
            DockPanel.SetDock(_caption, Dock.Right);
            Children.Add(new DockPanel { Children = { _caption, _label } });
            Children.Add(Bar);
            Update(value, light);
        }

        public void Update(PluginProgress value, bool light)
        {
            Tag = value;
            _label.Text = value.Label;
            _caption.Text = value.ValueText ?? $"{value.Value:0%}";
            Bar.Value = value.Value;
            Bar.Foreground = Tone(value.Tone, light);
            Bar.Background = light ? Brushes.Gainsboro : Brushes.DarkSlateGray;
        }
    }
}
