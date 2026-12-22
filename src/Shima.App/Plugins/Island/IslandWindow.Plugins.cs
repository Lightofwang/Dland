using System.Windows;
using System.Windows.Media;
using Shima.Core;
using Shima.Plugins;

namespace Shima;

public partial class IslandWindow
{
    private readonly SpringValue _pluginCardOpacity = new(0, 185, 27);
    private readonly PluginNoticeSlot _pluginNotices = new();
    private PluginStateStore? _plugins;
    private DeclarativeCardRenderer? _pluginRenderer;
    private string? _pluginId;
    private double _pluginCardHeight = ExpandedHeight;
    private PluginRightSplit? _pluginSplitValue;
    private bool _showPluginSplit;
    internal bool PluginCardOpen => _pluginId is not null;
    internal bool PluginSplitShown => _showPluginSplit;

    internal void AttachPlugins(PluginStateStore store)
    {
        DetachPlugins();
        _plugins = store;
        store.Changed += UpdatePluginSlot;
        UpdatePluginSlot("");
    }

    private void DetachPlugins()
    {
        UnsubscribePluginCard();
        if (_plugins is not null) _plugins.Changed -= UpdatePluginSlot;
        _plugins = null;
        _pluginNotices.ClearPending();
    }

    private void UpdatePluginSlot(string id)
    {
        if (_plugins is null || _isClosed) return;
        if (_plugins.Find(id) is null)
        {
            _pluginNotices.Remove(id);
            if (_activeMilestoneBanner is { Kind: SideBannerKind.PluginNotice } active && active.OwnerProviderId == id)
            {
                StopMilestoneBannerTimer();
                AdvanceMilestoneBannerQueue();
            }
        }

        var right = _plugins.RightId is { } chosen && _plugins.Find(chosen) is { Freshness: PluginFreshness.Fresh } view
            ? view.Snapshot?.RightSplit : null;
        if (right == _pluginSplitValue) return;
        _pluginSplitValue = right;
        PluginSplitText.Text = right?.Text ?? "";
        PluginSplitText.Width = right?.RingValue is not null ? 40 : 76;
        PluginRingHost.Visibility = right?.RingValue is not null ? Visibility.Visible : Visibility.Collapsed;
        if (right?.RingValue is { } value)
            PluginRing.StrokeDashArray = new DoubleCollection { value * 6 * Math.PI, 20 };
        UpdatePluginTheme();
        ApplyState(animate: true);
    }

    private void UpdatePluginTheme()
    {
        var light = _lightSurface.Current > 0.5;
        PluginRing.Stroke = DeclarativeCardRenderer.Tone(_pluginSplitValue?.Tone, light);
        if (PluginCardOpen && _pluginRenderer?.Light != light) RenderPluginCard();
    }

    internal void OpenPluginCard()
    {
        if (_plugins is null || _isClosed) return;
        if (_plugins.Enabled.FirstOrDefault() is not { } first)
        {
            ApplyState(animate: true);
            _plugins.OpenSettings();
            return;
        }
        SelectPlugin(first.Id);
    }

    private void SelectPlugin(string id)
    {
        if (_plugins?.Find(id) is null || _isClosed) return;
        ClearCompetingOverlaysFor(OverlayTarget.PluginCard);
        _collapseTimer.Stop();
        CancelMusicSeek();
        _expanded = false;
        if (_snapshotActive) EndContentTransition();
        if (!PluginCardOpen) _plugins.Changed += OnPluginCardChanged;
        _pluginId = id;
        _plugins.Select(id);
        DismissMilestoneIfViewingCurrent();
        RenderPluginCard();
        ApplyState(animate: true);
        if (_toolbarOpen) RefreshToolbarStates();
    }

    private void OnPluginCardChanged(string id)
    {
        if (_plugins is null || _pluginId is null) return;
        if (_plugins.Find(_pluginId) is null)
        {
            if (_plugins.Enabled.FirstOrDefault() is { } next) SelectPlugin(next.Id);
            else ClosePluginCard();
            return;
        }
        RenderPluginCard();
    }

    private void RenderPluginCard()
    {
        if (_pluginId is null || _plugins?.Find(_pluginId) is not { } selected) return;
        if (_pluginRenderer is null)
        {
            _pluginRenderer = new DeclarativeCardRenderer(SelectPlugin, id => _plugins?.Retry(id));
            PluginContent.Content = _pluginRenderer;
        }
        PluginContent.Visibility = Visibility.Visible;
        _pluginRenderer.Update(selected, _plugins.Enabled, _lightSurface.Current > 0.5);
        _pluginRenderer.MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height / _islandScale - 144, 80, 296);
        _pluginRenderer.Measure(new Size(ShelfContentWidth, double.PositiveInfinity));
        var height = Math.Max(ExpandedHeight, Math.Ceiling(_pluginRenderer.DesiredSize.Height + 36));
        _pluginRenderer.ScrollToHomeIfChanged();
        if (height == _pluginCardHeight && _height.Target == height) return;
        _pluginCardHeight = height;
        SetCanvasHeight(Math.Max(_canvasHeight, ShelfCanvasFor(height)));
        if (!_inApplyState) ApplyState(animate: true);
    }

    private void UnsubscribePluginCard()
    {
        if (PluginCardOpen && _plugins is not null) _plugins.Changed -= OnPluginCardChanged;
        _pluginId = null;
    }

    private void ClosePluginCard()
    {
        UnsubscribePluginCard();
        _hoverAutoExpandSuppressedUntilLeave = _hovering;
        ApplyState(animate: true);
        if (_toolbarOpen) RefreshToolbarStates();
    }

    private void MaybeCollapsePluginContent()
    {
        if (!PluginCardOpen && _pluginCardOpacity.IsAtRest && _pluginRenderer is not null)
        {
            PluginContent.Visibility = Visibility.Collapsed;
            PluginContent.Content = null;
            _pluginRenderer = null;
        }
    }

    internal bool OfferPluginNotice(string id, string noticeId, string text)
    {
        if (_isClosed || _renderingSuspended || _plugins?.Find(id) is null || id == _pluginId ||
            !_pluginNotices.Offer(id, noticeId, text, CurrentMilestoneClockMs())) return false;
        ApplyState(animate: true);
        return true;
    }

    private bool TryDisplayPluginNotice()
    {
        if (_milestoneBannerActive || _milestoneBannerQueue.Count > 0 || _renderingSuspended ||
            _pluginNotices.Take(CurrentMilestoneClockMs(), _pluginId) is not { } item ||
            _plugins?.Find(item.InstanceId) is null) return false;
        ShowMilestoneBanner(new SideBannerItem(SideBannerKind.PluginNotice, item.InstanceId, item.Text, null, true,
            Color.FromRgb(144, 213, 255), Color.FromRgb(21, 92, 128), OnClick: () => SelectPlugin(item.InstanceId)), false);
        return true;
    }
}
