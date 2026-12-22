using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Shima.Core;

namespace Shima.Settings;

public partial class SettingsWindow
{
    private sealed record HotkeyRow(TextBox Box, TextBlock Label, TextBlock Status, Button Clear);
    private readonly Dictionary<HotkeyKind, HotkeyRow> _hotkeyRows = [];

    private void WireHotkeys()
    {
        _hotkeyRows.Add(HotkeyKind.Expand, new(ExpandHotkeyBox, ExpandHotkeyLabelText, ExpandHotkeyStatus, ClearExpandHotkeyButton));
        _hotkeyRows.Add(HotkeyKind.Dot, new(DotHotkeyBox, DotHotkeyLabelText, DotHotkeyStatus, ClearDotHotkeyButton));
        _hotkeyRows.Add(HotkeyKind.Clipboard, new(ClipboardHotkeyBox, ClipboardHotkeyLabelText, ClipboardHotkeyStatus, ClearClipboardHotkeyButton));
        _hotkeyRows.Add(HotkeyKind.Files, new(FilesHotkeyBox, FilesHotkeyLabelText, FilesHotkeyStatus, ClearFilesHotkeyButton));
        _hotkeyRows.Add(HotkeyKind.Plugins, new(PluginsHotkeyBox, PluginsHotkeyLabelText, PluginsHotkeyStatus, ClearPluginsHotkeyButton));
        _hotkeyRows.Add(HotkeyKind.Settings, new(SettingsHotkeyBox, SettingsHotkeyLabelText, SettingsHotkeyStatus, ClearSettingsHotkeyButton));
        _hotkeyRows.Add(HotkeyKind.Hide, new(HideHotkeyBox, HideHotkeyLabelText, HideHotkeyStatus, ClearHideHotkeyButton));

        foreach (var (kind, row) in _hotkeyRows)
        {
            row.Box.PreviewKeyDown += (_, e) => CaptureHotkey(kind, e);
            row.Clear.Click += (_, _) => ApplyHotkey(kind, string.Empty);
        }

        ResetHotkeysButton.Click += (_, _) =>
        {
            _testTimeout.Stop();
            _awaitingTest = null;
            var ok = _bridge.ApplyResetSection(SettingsSection.Hotkeys);
            foreach (var kind in _hotkeyRows.Keys) ShowHotkey(kind);
            Status(ResetHotkeysFeedback, ok ? Loc.Pick("All shortcuts cleared.", "已清除全部快捷键。") : Loc.Settings.ResetFailed, ok);
        };
    }

    private void LocalizeHotkeys()
    {
        HotkeysDrawer.Header = Loc.Settings.NavHotkeys;
        HotkeysCardHintText.Text = Loc.Settings.HotkeysCardHint;
        ResetHotkeysButton.Content = Loc.Settings.ResetHotkeys;
        ResetHotkeysFeedback.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(ResetHotkeysButton, Loc.Settings.ResetHotkeys);
        AutomationProperties.SetHelpText(ResetHotkeysButton, Loc.Settings.ResetHotkeysHint);
        foreach (var (kind, row) in _hotkeyRows)
        {
            var title = Hotkey.DisplayName(kind);
            row.Label.Text = title;
            row.Box.ToolTip = Loc.Settings.HotkeyBoxTooltip;
            AutomationProperties.SetName(row.Box, title);
            AutomationProperties.SetHelpText(row.Box, Loc.Settings.HotkeysCardHint);
            row.Clear.Content = Loc.Settings.ClearHotkey;
            AutomationProperties.SetName(row.Clear, Loc.Pick($"Clear shortcut for {title}", $"清除「{title}」快捷键"));
            if (kind != _awaitingTest) ShowHotkey(kind);
            else Status(row.Status, Loc.Settings.HotkeyAwaitingPress(row.Box.Text), ok: true);
        }
    }

    private string HotkeyText(HotkeyKind kind)
    {
        var active = _bridge.HotkeyLabel(kind);
        if (!string.IsNullOrEmpty(active)) return active;
        return _bridge.Config.GetHotkey(kind) ?? Loc.Settings.HotkeyNone;
    }

    private void ShowHotkey(HotkeyKind kind)
    {
        var row = _hotkeyRows[kind];
        row.Box.Text = HotkeyText(kind);
        var active = !string.IsNullOrEmpty(_bridge.HotkeyLabel(kind));
        var saved = !string.IsNullOrEmpty(_bridge.Config.GetHotkey(kind));
        row.Clear.IsEnabled = active || saved;
        if (saved && !active) Status(row.Status, Loc.Settings.HotkeyInactive, ok: false);
        else row.Status.Visibility = Visibility.Collapsed;
    }

    private void ApplyHotkey(HotkeyKind kind, string requested)
    {
        if (_awaitingTest is { } prev)
        {
            _testTimeout.Stop();
            _awaitingTest = null;
            ShowHotkey(prev);
        }

        ResetHotkeysFeedback.Visibility = Visibility.Collapsed;
        var config = _bridge.Config;
        var previous = config.GetHotkey(kind);
        var active = _bridge.HotkeyLabel(kind);
        var applied = _bridge.SetHotkey(kind, requested);
        if (applied is null)
        {
            ShowHotkey(kind);
            Status(StatusOf(kind), requested.Length == 0
                ? Loc.Pick("Couldn’t clear the shortcut.", "未能清除快捷键。")
                : Loc.Settings.HotkeyRegisterFailed(requested), ok: false);
            return;
        }

        config.SetHotkey(kind, applied);
        if (!config.TrySave(out _))
        {
            // A saved shortcut may be inactive because another program owns it.
            // Restore the previous on-disk preference and live registration separately.
            config.SetHotkey(kind, previous);
            var restored = _bridge.SetHotkey(kind, active ?? string.Empty) is not null;
            ShowHotkey(kind);
            Status(StatusOf(kind), restored ? Loc.Settings.HotkeySaveFailed : Loc.Settings.HotkeyRestoreFailed, ok: false);
            return;
        }

        ShowHotkey(kind);
        if (applied.Length == 0) return;
        _awaitingTest = kind;
        Status(StatusOf(kind), Loc.Settings.HotkeyAwaitingPress(applied), ok: true);
        _testTimeout.Start();
    }
}
