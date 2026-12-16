using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using Shima.Core;

namespace Shima.Rendering;

/// <summary>
/// Pure WPF context-window breakdown card rendered inside <see cref="AgyContextPreviewWindow"/>
/// (and instantiated directly by headless STA regression tests). Adapts to Dark / Light island
/// surfaces using frozen brushes and zero per-frame allocations.
/// </summary>
internal sealed class AgyContextPreviewCard : Border
{
    internal const double CardWidthDip = 252.0;

    private static readonly FontFamily DefaultUiFont = new("Microsoft YaHei UI, Segoe UI");

    // Surface / text / hairline brushes (Dark & Light)
    private static readonly Brush DarkBgBrush = Frozen(0xFA, 0x00, 0x00, 0x00);
    private static readonly Brush LightBgBrush = Frozen(0xF7, 0xF5, 0xF5, 0xF7);
    private static readonly Brush DarkBorderBrush = Frozen(0x2E, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightBorderBrush = Frozen(0x24, 0x00, 0x00, 0x00);
    private static readonly Brush DarkInkBrush = Frozen(0xF5, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightInkBrush = Frozen(0xFF, 0x1D, 0x1D, 0x1F);
    private static readonly Brush DarkSecondaryBrush = Frozen(0x8C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightSecondaryBrush = Frozen(0x99, 0x1D, 0x1D, 0x1F);
    private static readonly Brush DarkMutedBrush = Frozen(0x66, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightMutedBrush = Frozen(0x75, 0x1D, 0x1D, 0x1F);
    private static readonly Brush DarkHairlineBrush = Frozen(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightHairlineBrush = Frozen(0x1E, 0x00, 0x00, 0x00);
    private static readonly Brush DarkTrackBrush = Frozen(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightTrackBrush = Frozen(0x1C, 0x00, 0x00, 0x00);
    private static readonly Brush DarkBadgeBrush = Frozen(0x1C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightBadgeBrush = Frozen(0x12, 0x00, 0x00, 0x00);

    // Semantic alert tones
    private static readonly Brush DarkGoodBrush = Frozen(0xFF, 0x34, 0xC7, 0x59);
    private static readonly Brush LightGoodBrush = Frozen(0xFF, 0x24, 0x8A, 0x3D);
    private static readonly Brush DarkWarningBrush = Frozen(0xFF, 0xFF, 0xD6, 0x0A);
    private static readonly Brush LightWarningBrush = Frozen(0xFF, 0xB2, 0x50, 0x00);
    private static readonly Brush DarkCriticalBrush = Frozen(0xFF, 0xFF, 0x45, 0x3A);
    private static readonly Brush LightCriticalBrush = Frozen(0xFF, 0xD7, 0x00, 0x15);

    // 8 native categories + fallback colors (Dark & Light)
    private static readonly Brush DarkCatChat = Frozen(0xFF, 0x60, 0xA5, 0xFA);
    private static readonly Brush LightCatChat = Frozen(0xFF, 0x00, 0x66, 0xCC);
    private static readonly Brush DarkCatSys = Frozen(0xFF, 0xFB, 0x92, 0x3C);
    private static readonly Brush LightCatSys = Frozen(0xFF, 0xC2, 0x41, 0x0C);
    private static readonly Brush DarkCatTools = Frozen(0xFF, 0x2D, 0xD4, 0xBF);
    private static readonly Brush LightCatTools = Frozen(0xFF, 0x0D, 0x94, 0x88);
    private static readonly Brush DarkCatMcp = Frozen(0xFF, 0xFA, 0xCC, 0x15);
    private static readonly Brush LightCatMcp = Frozen(0xFF, 0xA1, 0x62, 0x07);
    private static readonly Brush DarkCatSkills = Frozen(0xFF, 0xC0, 0x84, 0xFC);
    private static readonly Brush LightCatSkills = Frozen(0xFF, 0x7C, 0x3A, 0xED);
    private static readonly Brush DarkCatRules = Frozen(0xFF, 0x94, 0xA3, 0xB8);
    private static readonly Brush LightCatRules = Frozen(0xFF, 0x64, 0x74, 0x8B);
    private static readonly Brush DarkCatSubagents = Frozen(0xFF, 0x34, 0xD3, 0x99);
    private static readonly Brush LightCatSubagents = Frozen(0xFF, 0x05, 0x96, 0x69);
    private static readonly Brush DarkCatPlugins = Frozen(0xFF, 0xF4, 0x72, 0xB6);
    private static readonly Brush LightCatPlugins = Frozen(0xFF, 0xBE, 0x18, 0x5D);
    private static readonly Brush DarkCatOther = Frozen(0xFF, 0x64, 0x74, 0x8B);
    private static readonly Brush LightCatOther = Frozen(0xFF, 0x94, 0xA3, 0xB8);

    private static readonly Geometry WarnTriangleGeo = FreezeGeometry("M 12,4 L 2.8,20 L 21.2,20 Z");
    private static readonly Geometry WarnBangGeo = FreezeGeometry("M 12,10 L 12,14.5 M 12,17.2 L 12,17.4");
    private static readonly Geometry CheckCircleGeo = FreezeGeometry("M 12,3 A 9,9 0 1 0 12,21 A 9,9 0 1 0 12,3");
    private static readonly Geometry CheckMarkGeo = FreezeGeometry("M 8,12.4 L 10.7,15.1 L 16,9.6");

    private readonly StackPanel _root = new();

    public AgyContextPreviewCard()
    {
        Width = CardWidthDip;
        CornerRadius = new CornerRadius(14);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(13, 12, 13, 11);
        Child = _root;
        ApplyShellTheme(lightSurface: false);
    }

    internal static Brush ShellBackground(bool lightSurface) => lightSurface ? LightBgBrush : DarkBgBrush;

    internal static Brush ShellBorder(bool lightSurface) => lightSurface ? LightBorderBrush : DarkBorderBrush;

    internal static Brush CategoryBrush(AgyContextCategoryKind kind, bool lightSurface) => kind switch
    {
        AgyContextCategoryKind.ChatMessages => lightSurface ? LightCatChat : DarkCatChat,
        AgyContextCategoryKind.SystemPrompt => lightSurface ? LightCatSys : DarkCatSys,
        AgyContextCategoryKind.Tools => lightSurface ? LightCatTools : DarkCatTools,
        AgyContextCategoryKind.McpTools => lightSurface ? LightCatMcp : DarkCatMcp,
        AgyContextCategoryKind.Skills => lightSurface ? LightCatSkills : DarkCatSkills,
        AgyContextCategoryKind.Rules => lightSurface ? LightCatRules : DarkCatRules,
        AgyContextCategoryKind.Subagents => lightSurface ? LightCatSubagents : DarkCatSubagents,
        AgyContextCategoryKind.Plugins => lightSurface ? LightCatPlugins : DarkCatPlugins,
        _ => lightSurface ? LightCatOther : DarkCatOther,
    };

    public void ApplyShellTheme(bool lightSurface)
    {
        Background = ShellBackground(lightSurface);
        BorderBrush = ShellBorder(lightSurface);
    }

    public void Update(AgyRunningTaskInfo task, bool lightSurface, FontFamily? uiFont = null)
    {
        ApplyShellTheme(lightSurface);
        _root.Children.Clear();

        var font = uiFont ?? DefaultUiFont;
        var ink = lightSurface ? LightInkBrush : DarkInkBrush;
        var secondary = lightSurface ? LightSecondaryBrush : DarkSecondaryBrush;
        var muted = lightSurface ? LightMutedBrush : DarkMutedBrush;
        var hairline = lightSurface ? LightHairlineBrush : DarkHairlineBrush;
        var track = lightSurface ? LightTrackBrush : DarkTrackBrush;
        var badge = lightSurface ? LightBadgeBrush : DarkBadgeBrush;

        // 1. Header row: "Context  <shortModel>" + optional checklist count chip "3/5"
        var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleTb = new TextBlock
        {
            Text = Loc.Island.AgyContextTitle,
            FontFamily = font,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleTb, 0);
        header.Children.Add(titleTb);

        var shortModel = !string.IsNullOrWhiteSpace(task.ModelName)
            ? AgyQuotaFormat.ShortenModelName(task.ModelName)
            : "AGY";
        if (string.IsNullOrWhiteSpace(shortModel)) shortModel = "AGY";
        var modelTb = new TextBlock
        {
            Text = shortModel,
            FontFamily = font,
            FontSize = 11,
            Foreground = muted,
            Margin = new Thickness(6, 0, 6, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(modelTb, 1);
        header.Children.Add(modelTb);

        if (task.Checklist is { HasValidProgress: true } checklist)
        {
            var checkChip = new Border
            {
                Background = badge,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"{checklist.Done}/{checklist.Total}",
                    FontFamily = font,
                    FontSize = 9.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = secondary,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Typography.SetNumeralAlignment((TextBlock)checkChip.Child, FontNumeralAlignment.Tabular);
            Grid.SetColumn(checkChip, 2);
            header.Children.Add(checkChip);
        }

        _root.Children.Add(header);

        // 2. Empty / unknown context state (no fabricated 0%)
        if (task.Context is not { IsValid: true } ctx)
        {
            _root.Children.Add(new TextBlock
            {
                Text = Loc.Island.AgyContextEmpty,
                FontFamily = font,
                FontSize = 11,
                Foreground = secondary,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
                Margin = new Thickness(0, 2, 0, 1),
            });
            return;
        }

        // 3. Headline: "17% used" + "172.4K / 1M"
        var headRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pctText = AgyQuotaFormat.FormatContextPercent(ctx);
        var usedTb = new TextBlock { VerticalAlignment = VerticalAlignment.Bottom };
        Typography.SetNumeralAlignment(usedTb, FontNumeralAlignment.Tabular);
        usedTb.Inlines.Add(new Run(pctText)
        {
            FontFamily = font,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = ink,
        });
        usedTb.Inlines.Add(new Run(" " + Loc.Island.AgyContextUsedSuffix)
        {
            FontFamily = font,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = secondary,
        });
        Grid.SetColumn(usedTb, 0);
        headRow.Children.Add(usedTb);

        var shownUsed = Math.Min(ctx.UsedTokens, ctx.MaxContextTokens);
        var totalTb = new TextBlock
        {
            Text = $"{AgyQuotaFormat.FormatTokens(shownUsed)} / {AgyQuotaFormat.FormatTokens(ctx.MaxContextTokens)}",
            FontFamily = font,
            FontSize = 11,
            Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8, 0, 0, 1),
        };
        Typography.SetNumeralAlignment(totalTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(totalTb, 1);
        headRow.Children.Add(totalTb);

        _root.Children.Add(headRow);

        // 4. Multi-segment bar (or degraded single bar when field 3 breakdown is absent)
        _root.Children.Add(BuildSegmentedBar(ctx, lightSurface, track));

        // 5. Category breakdown rows + separator + Free row
        var listPanel = new StackPanel();
        if (ctx.HasBreakdown)
        {
            for (var i = 0; i < ctx.Categories.Count; i++)
            {
                var slice = ctx.Categories[i];
                if (slice.Tokens <= 0) continue;
                var sharePct = (double)slice.Tokens / ctx.MaxContextTokens * 100.0;
                listPanel.Children.Add(BuildBreakdownRow(
                    font,
                    CategoryBrush(slice.Kind, lightSurface),
                    Loc.Island.AgyContextCategoryLabel(slice.Kind),
                    AgyQuotaFormat.FormatTokens(slice.Tokens),
                    FormatOneDecimalPercent(sharePct),
                    ink,
                    secondary,
                    isFreeRow: false));
            }
        }
        else
        {
            var usedPct = ctx.UsageFraction * 100.0;
            listPanel.Children.Add(BuildBreakdownRow(
                font,
                ResolveToneBarBrush(ctx.Tone, lightSurface),
                Loc.Island.AgyContextUsedRow,
                AgyQuotaFormat.FormatTokens(ctx.UsedTokens),
                FormatOneDecimalPercent(usedPct),
                ink,
                secondary,
                isFreeRow: false));
        }

        var freePct = (double)ctx.FreeTokens / ctx.MaxContextTokens * 100.0;
        var freeHost = new Border
        {
            BorderBrush = hairline,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 5, 0, 0),
            Padding = new Thickness(0, 5, 0, 0),
            Child = BuildBreakdownRow(
                font,
                track,
                Loc.Island.AgyContextFree,
                AgyQuotaFormat.FormatTokens(ctx.FreeTokens),
                FormatOneDecimalPercent(freePct),
                secondary,
                secondary,
                isFreeRow: true),
        };
        listPanel.Children.Add(freeHost);
        _root.Children.Add(listPanel);

        // 6. Contextual alert pill (compacted / overflow / critical >=92% / warning >=80%)
        var alert = TryBuildAlertPill(ctx, lightSurface, font, ink, badge);
        if (alert is not null)
            _root.Children.Add(alert);
    }

    private static Border BuildSegmentedBar(AgyContextWindowSnapshot ctx, bool lightSurface, Brush trackBrush)
    {
        var barGrid = new Grid { ClipToBounds = true };
        // WPF Border.ClipToBounds 仅按外接矩形裁剪子级，显式设置与外框一致的冻结圆角裁剪（r=3）
        barGrid.SizeChanged += (_, e) => ApplyRoundedRectClip(barGrid, e.NewSize, radius: 3.0);
        var col = 0;

        if (ctx.HasBreakdown)
        {
            var denom = ctx.IsOverflow ? Math.Max(1.0, (double)ctx.UsedTokens) : (double)ctx.MaxContextTokens;
            var emitted = 0;
            for (var i = 0; i < ctx.Categories.Count; i++)
            {
                var slice = ctx.Categories[i];
                if (slice.Tokens <= 0) continue;

                if (emitted > 0)
                {
                    barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Pixel) });
                    col++;
                }

                var weight = Math.Max(0.0001, slice.Tokens / denom);
                barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });

                var seg = new Border { Background = CategoryBrush(slice.Kind, lightSurface) };
                Grid.SetColumn(seg, col);
                barGrid.Children.Add(seg);
                col++;
                emitted++;
            }

            if (!ctx.IsOverflow && ctx.FreeTokens > 0)
            {
                var freeWeight = Math.Max(0.0001, ctx.FreeTokens / denom);
                barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(freeWeight, GridUnitType.Star) });
            }
        }
        else
        {
            var usedWeight = Math.Clamp(ctx.ClampedFraction, 0.0, 1.0);
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(usedWeight, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0, 1.0 - usedWeight), GridUnitType.Star) });
            if (usedWeight > 0.0001)
            {
                var fill = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    Background = ResolveToneBarBrush(ctx.Tone, lightSurface),
                };
                Grid.SetColumn(fill, 0);
                barGrid.Children.Add(fill);
            }
        }

        return new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = trackBrush,
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, 10),
            Child = barGrid,
        };
    }

    private static Grid BuildBreakdownRow(
        FontFamily font,
        Brush swatchBrush,
        string label,
        string tokenText,
        string pctText,
        Brush primaryFg,
        Brush secondaryFg,
        bool isFreeRow)
    {
        var row = new Grid { Height = 20 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42, GridUnitType.Pixel) });

        var swatch = new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(2.5),
            Background = swatchBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        Grid.SetColumn(swatch, 0);
        row.Children.Add(swatch);

        var nameTb = new TextBlock
        {
            Text = label,
            FontFamily = font,
            FontSize = 11,
            Foreground = primaryFg,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(nameTb, 1);
        row.Children.Add(nameTb);

        var tokTb = new TextBlock
        {
            Text = tokenText,
            FontFamily = font,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = secondaryFg,
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(tokTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(tokTb, 2);
        row.Children.Add(tokTb);

        var pctTb = new TextBlock
        {
            Text = pctText,
            FontFamily = font,
            FontSize = 11,
            FontWeight = isFreeRow ? FontWeights.Medium : FontWeights.SemiBold,
            Foreground = primaryFg,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(pctTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(pctTb, 3);
        row.Children.Add(pctTb);

        return row;
    }

    private static Border? TryBuildAlertPill(
        AgyContextWindowSnapshot ctx,
        bool lightSurface,
        FontFamily font,
        Brush textBrush,
        Brush pillBg)
    {
        Brush iconBrush;
        bool isCheckIcon;
        string message;

        if (ctx.LastCompactedSavedTokens is { } saved && saved > 0
            && !ctx.IsOverflow
            && ctx.Tone == AgyContextTone.Normal)
        {
            iconBrush = lightSurface ? LightGoodBrush : DarkGoodBrush;
            isCheckIcon = true;
            message = Loc.Island.AgyContextCompactedAlert(AgyQuotaFormat.FormatTokens(saved));
        }
        else if (ctx.IsOverflow)
        {
            iconBrush = lightSurface ? LightCriticalBrush : DarkCriticalBrush;
            isCheckIcon = false;
            message = Loc.Island.AgyContextOverflowAlert(AgyQuotaFormat.FormatTokens(ctx.OverflowTokens));
        }
        else if (ctx.Tone == AgyContextTone.Critical)
        {
            iconBrush = lightSurface ? LightCriticalBrush : DarkCriticalBrush;
            isCheckIcon = false;
            var etaStr = ctx.EstimatedTimeToFull is { } eta && eta > TimeSpan.Zero
                ? AgyQuotaFormat.FormatShortDuration(eta)
                : null;
            message = Loc.Island.AgyContextCriticalAlert(etaStr);
        }
        else if (ctx.Tone == AgyContextTone.Warning)
        {
            iconBrush = lightSurface ? LightWarningBrush : DarkWarningBrush;
            isCheckIcon = false;
            var etaStr = ctx.EstimatedTimeToFull is { } eta && eta > TimeSpan.Zero
                ? AgyQuotaFormat.FormatShortDuration(eta)
                : null;
            message = Loc.Island.AgyContextWarningAlert(AgyQuotaFormat.FormatContextPercent(ctx), etaStr);
        }
        else
        {
            return null;
        }

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconCanvas = new Viewbox
        {
            Width = 13,
            Height = 13,
            Margin = new Thickness(0, 1, 7, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Child = BuildAlertIcon(iconBrush, isCheckIcon),
        };
        Grid.SetColumn(iconCanvas, 0);
        row.Children.Add(iconCanvas);

        var msgTb = new TextBlock
        {
            Text = message,
            FontFamily = font,
            FontSize = 10.5,
            Foreground = textBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 15,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(msgTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(msgTb, 1);
        row.Children.Add(msgTb);

        return new Border
        {
            Background = pillBg,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 9, 0, 0),
            Child = row,
        };
    }

    private static Canvas BuildAlertIcon(Brush strokeBrush, bool isCheck)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        if (isCheck)
        {
            canvas.Children.Add(new Path
            {
                Data = CheckCircleGeo,
                Stroke = strokeBrush,
                StrokeThickness = 1.8,
                StrokeLineJoin = PenLineJoin.Round,
            });
            canvas.Children.Add(new Path
            {
                Data = CheckMarkGeo,
                Stroke = strokeBrush,
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
            });
        }
        else
        {
            canvas.Children.Add(new Path
            {
                Data = WarnTriangleGeo,
                Stroke = strokeBrush,
                StrokeThickness = 1.7,
                StrokeLineJoin = PenLineJoin.Round,
            });
            canvas.Children.Add(new Path
            {
                Data = WarnBangGeo,
                Stroke = strokeBrush,
                StrokeThickness = 1.7,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            });
        }
        return canvas;
    }

    private static void ApplyRoundedRectClip(UIElement target, Size size, double radius)
    {
        if (size.Width <= 0.0 || size.Height <= 0.0)
        {
            target.Clip = null;
            return;
        }

        var clip = new RectangleGeometry(new Rect(0, 0, size.Width, size.Height), radius, radius);
        clip.Freeze();
        target.Clip = clip;
    }

    private static Brush ResolveToneBarBrush(AgyContextTone tone, bool lightSurface) => tone switch
    {
        AgyContextTone.Critical => lightSurface ? LightCriticalBrush : DarkCriticalBrush,
        AgyContextTone.Warning => lightSurface ? LightWarningBrush : DarkWarningBrush,
        _ => lightSurface ? LightCatChat : DarkCatChat,
    };

    private static string FormatOneDecimalPercent(double pct)
    {
        if (!double.IsFinite(pct) || pct <= 0.0) return "0.0%";
        return Math.Round(pct, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Geometry FreezeGeometry(string pathData)
    {
        var geo = Geometry.Parse(pathData);
        if (geo.CanFreeze) geo.Freeze();
        return geo;
    }
}
