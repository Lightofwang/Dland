using System.Runtime.CompilerServices;
using System.Windows;
using Shima;
using Shima.Rendering;
using Shima.Settings;

namespace WeatherProbe;

/// <summary>
/// Keep the actual WPF show/hide lifecycle for activation and popover tests.
/// Suppress only the native window, leaving the child visuals available for screenshot tests.
/// This entry point belongs to WeatherProbe, never to the desktop app.
/// </summary>
internal static class ProbeWindowIsolation
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        Isolate(typeof(IslandWindow));
        Isolate(typeof(AgyContextPreviewWindow));
        Isolate(typeof(NetEaseSmtcGuideWindow));
    }

    private static void Isolate(Type type)
    {
        UIElement.OpacityProperty.OverrideMetadata(type,
            new FrameworkPropertyMetadata(0d, null, (_, _) => 0d));
        Window.ShowActivatedProperty.OverrideMetadata(type,
            new FrameworkPropertyMetadata(false, null, (_, _) => false));
        Window.ShowInTaskbarProperty.OverrideMetadata(type,
            new FrameworkPropertyMetadata(false, null, (_, _) => false));
        Window.TopmostProperty.OverrideMetadata(type,
            new FrameworkPropertyMetadata(false, null, (_, _) => false));
    }
}
