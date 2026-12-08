using System.Diagnostics;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.UI.Text;

namespace ChingSerials.App.Blocks.ReceiveViewport.Rendering;

/// <summary>
/// Manages DirectWrite <see cref="CanvasTextFormat"/> instances and monospace cell metrics
/// (<see cref="CharAdvance"/>, <see cref="LineHeight"/>) for <see cref="LogCanvasRenderer"/>.
/// Supports re-entrant <see cref="ReleaseFormats"/> / <see cref="EnsureFormats"/> across tab unload/reload.
/// </summary>
internal sealed class CanvasTypography : IDisposable
{
    private static readonly FontWeight _semiBoldWeight = new() { Weight = 600 };

    private readonly string[] _installedFontFamilies;

    private CanvasTextFormat? _payloadWrapFormat;
    private CanvasTextFormat? _payloadNoWrapFormat;
    private CanvasTextFormat? _gutterFormat;
    private CanvasTextFormat? _badgeFormat;
    private CanvasTextLayout? _rxBadgeLayout;
    private CanvasTextLayout? _txBadgeLayout;
    private CanvasTextLayout? _sysBadgeLayout;
    private CanvasTextLayout? _mcpBadgeLayout;
    private string _resolvedFontFamily = "Cascadia Mono";
    private double _fontSize = 13.0;
    private double _charAdvance = 7.8;
    private double _lineHeight = 18.0;

    public CanvasTypography()
    {
        try
        {
            _installedFontFamilies = CanvasTextFormat.GetSystemFontFamilies();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed enumerating system fonts for Win2D: {ex.Message}");
            _installedFontFamilies = ["Cascadia Mono", "Consolas", "Courier New", "Segoe UI"];
        }
    }

    public CanvasTextFormat? PayloadWrapFormat => _payloadWrapFormat;

    public CanvasTextFormat? PayloadNoWrapFormat => _payloadNoWrapFormat;

    public CanvasTextFormat? GutterFormat => _gutterFormat;

    public CanvasTextFormat? BadgeFormat => _badgeFormat;

    public CanvasTextLayout? McpBadgeLayout => _mcpBadgeLayout;

    public CanvasTextLayout? TryGetStandardBadgeLayout(string badgeText) =>
        badgeText switch
        {
            "RX" => _rxBadgeLayout,
            "TX" => _txBadgeLayout,
            "SYS" => _sysBadgeLayout,
            _ => null,
        };

    public double CharAdvance => _charAdvance;

    public double LineHeight => _lineHeight;

    public string ResolvedFontFamily => _resolvedFontFamily;

    public bool HasFormats => _payloadWrapFormat is not null;

    /// <summary>
    /// Updates typography parameters. Rebuilds formats immediately only when <paramref name="device"/>
    /// is currently attached; otherwise marks formats for lazy creation on next <see cref="EnsureFormats"/>.
    /// </summary>
    public bool Update(double fontSize, string? configuredFamily, CanvasDevice? device)
    {
        var clampedSize = Math.Clamp(fontSize, 8.0, 32.0);
        var resolvedFamily = LogFontFamilyResolver.ResolveDirectWriteFamily(configuredFamily, _installedFontFamilies);

        if (Math.Abs(clampedSize - _fontSize) < 0.05
            && string.Equals(resolvedFamily, _resolvedFontFamily, StringComparison.Ordinal)
            && (_payloadWrapFormat is not null || device is null))
        {
            return false;
        }

        _fontSize = clampedSize;
        _resolvedFontFamily = resolvedFamily;

        if (device is not null)
        {
            RebuildFormats(device);
        }
        else
        {
            ReleaseFormats();
            _charAdvance = Math.Max(4.0, _fontSize * 0.6);
            _lineHeight = Math.Max(12.0, Math.Ceiling(_fontSize * 1.38));
        }

        return true;
    }

    public void EnsureFormats(CanvasDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (_payloadWrapFormat is not null)
        {
            return;
        }

        RebuildFormats(device);
    }

    public void ReleaseFormats()
    {
        _rxBadgeLayout?.Dispose();
        _rxBadgeLayout = null;
        _txBadgeLayout?.Dispose();
        _txBadgeLayout = null;
        _sysBadgeLayout?.Dispose();
        _sysBadgeLayout = null;
        _mcpBadgeLayout?.Dispose();
        _mcpBadgeLayout = null;
        _payloadWrapFormat?.Dispose();
        _payloadWrapFormat = null;
        _payloadNoWrapFormat?.Dispose();
        _payloadNoWrapFormat = null;
        _gutterFormat?.Dispose();
        _gutterFormat = null;
        _badgeFormat?.Dispose();
        _badgeFormat = null;
    }

    public void Dispose() => ReleaseFormats();

    private void RebuildFormats(CanvasDevice device)
    {
        ReleaseFormats();

        var size = (float)_fontSize;
        _payloadWrapFormat = new CanvasTextFormat
        {
            FontFamily = _resolvedFontFamily,
            FontSize = size,
            WordWrapping = CanvasWordWrapping.Wrap,
        };

        _payloadNoWrapFormat = new CanvasTextFormat
        {
            FontFamily = _resolvedFontFamily,
            FontSize = size,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };

        _gutterFormat = new CanvasTextFormat
        {
            FontFamily = _resolvedFontFamily,
            FontSize = size,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };

        _badgeFormat = new CanvasTextFormat
        {
            FontFamily = _resolvedFontFamily,
            FontSize = size,
            FontWeight = _semiBoldWeight,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
            TrimmingSign = CanvasTrimmingSign.Ellipsis,
        };

        using var sample = new CanvasTextLayout(device, "0000000000", _gutterFormat, 500f, 100f);
        _charAdvance = Math.Max(4.0, sample.LayoutBounds.Width / 10.0);
        _lineHeight = Math.Max(12.0, Math.Ceiling(sample.LayoutBounds.Height));

        var badgeHeight = (float)_lineHeight + 8f;
        _rxBadgeLayout = new CanvasTextLayout(device, "RX", _badgeFormat, 120f, badgeHeight);
        _txBadgeLayout = new CanvasTextLayout(device, "TX", _badgeFormat, 120f, badgeHeight);
        _sysBadgeLayout = new CanvasTextLayout(device, "SYS", _badgeFormat, 120f, badgeHeight);
        _mcpBadgeLayout = new CanvasTextLayout(device, "[MCP]", _badgeFormat, 120f, badgeHeight);
    }
}
