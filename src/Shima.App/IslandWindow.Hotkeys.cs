using System.Windows.Interop;
using Shima.Core;
using Shima.Interop;

namespace Shima;

public partial class IslandWindow
{
    private const uint NoRepeat = 0x4000;
    private sealed record BindingInfo(int Id, uint Mods, uint Key, string Label);
    private readonly Dictionary<HotkeyKind, BindingInfo> _bindings = new();
    private readonly Dictionary<HotkeyKind, string> _startupKeys = new();
    private HwndSource? _hwndSource;
    internal Action? OpenSettingsFromHotkey { get; set; }
    internal Func<ShelfMode, bool>? CanOpenShelfFromHotkey { get; set; }
    public event Action<HotkeyKind>? HotkeyFired;
    public event Action<bool>? DotModeChanged;

    public string? HotkeyLabel(HotkeyKind kind) => _bindings.GetValueOrDefault(kind)?.Label;
    public string? ExpandHotkeyLabel => HotkeyLabel(HotkeyKind.Expand);
    public string? DotHotkeyLabel => HotkeyLabel(HotkeyKind.Dot);

    internal void PrepareHotkeys(AppConfig config)
    {
        _startupKeys.Clear();
        foreach (var kind in Enum.GetValues<HotkeyKind>())
            if (config.GetHotkey(kind) is { Length: > 0 } value) _startupKeys[kind] = value;
    }

    private void RegisterHotKeys()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        _hwndSource?.RemoveHook(OnWndProc);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(OnWndProc);
        foreach (var (kind, value) in _startupKeys)
            TrySetHotkey(kind, value);
        _startupKeys.Clear();
    }

    public string? TrySetHotkey(HotkeyKind kind, string? text)
    {
        if (_isClosed || !Enum.IsDefined(kind) || text is null) return null;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return null;
        var old = _bindings.GetValueOrDefault(kind);
        if (text.Length == 0)
        {
            if (old != null && !NativeMethods.UnregisterHotKey(hwnd, old.Id)) return null;
            _bindings.Remove(kind);
            return string.Empty;
        }
        if (!Core.Hotkey.TryParse(text, out var mods, out var key, out var label)) return null;
        if (old?.Mods == mods && old.Key == key) return old.Label;
        if (_bindings.Values.Any(x => x.Mods == mods && x.Key == key)) return null;

        // Alternate registration IDs only. A conflict never releases the previous key
        // and never tries a combination the user did not request.
        int primaryId = 0xA101 + (int)kind;
        int id = old?.Id == primaryId ? primaryId + 0x100 : primaryId;
        if (!NativeMethods.RegisterHotKey(hwnd, id, mods | NoRepeat, key)) return null;
        if (old != null && !NativeMethods.UnregisterHotKey(hwnd, old.Id))
        {
            NativeMethods.UnregisterHotKey(hwnd, id);
            return null;
        }
        _bindings[kind] = new BindingInfo(id, mods, key, label);
        return label;
    }

    public void ResetHotkeysToDefault() => ReleaseHotkeys(new WindowInteropHelper(this).Handle);

    private void ReleaseHotkeys(IntPtr hwnd)
    {
        _startupKeys.Clear();
        if (hwnd != IntPtr.Zero)
            foreach (var binding in _bindings.Values)
                NativeMethods.UnregisterHotKey(hwnd, binding.Id);
        _bindings.Clear();
    }

    internal bool DispatchHotkey(int id, IntPtr data)
    {
        if (_isClosed) return false;
        var key = (uint)data.ToInt64() >> 16;
        var mods = (uint)data.ToInt64() & 0xffff & ~NoRepeat;
        foreach (var (kind, binding) in _bindings)
        {
            if (binding.Id != id || binding.Key != key || binding.Mods != mods) continue;
            RunHotkey(kind);
            HotkeyFired?.Invoke(kind);
            return true;
        }
        return false;
    }

    private void RunHotkey(HotkeyKind kind)
    {
        switch (kind)
        {
            case HotkeyKind.Expand:
                if (IsManuallyHidden) SetManuallyHidden(false);
                else ToggleExpanded();
                break;
            case HotkeyKind.Dot:
                SetManuallyHidden(false);
                SetDotMode(!_dotMode);
                DotModeChanged?.Invoke(_dotMode);
                break;
            case HotkeyKind.Clipboard:
            case HotkeyKind.Files:
                var mode = kind == HotkeyKind.Files ? ShelfMode.Files : ShelfMode.Clipboard;
                if (CanOpenShelfFromHotkey?.Invoke(mode) != true) return;
                SetManuallyHidden(false);
                OpenShelf(mode);
                break;
            case HotkeyKind.Plugins:
                if (_plugins is null) return;
                if (_plugins.Enabled.Count > 0) SetManuallyHidden(false);
                OpenPluginCard();
                break;
            case HotkeyKind.Settings:
                OpenSettingsFromHotkey?.Invoke();
                break;
            case HotkeyKind.Hide:
                SetManuallyHidden(!IsManuallyHidden);
                break;
        }
    }
}
