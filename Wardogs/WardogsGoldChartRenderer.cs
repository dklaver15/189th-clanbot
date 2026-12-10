using System.Globalization;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace ClanGuardBot.Services;

/// <summary>
/// Draws the WARDOGS gold price over the last 30 days as a PNG for the gold
/// embeds (attached as <see cref="FileName"/> and shown with an
/// <c>attachment://</c> image URL).
///
/// Same approach and dark/gold palette as <see cref="MemberActivityChartRenderer"/>:
/// SkiaSharp directly, 1800×600 so it stays sharp when expanded. The line is
/// drawn straight between days rather than smoothed: each day is one fixed
/// price, and a curve would invent prices in between. The y-axis starts at
/// zero so the size of a move isn't exaggerated.
///
/// Throws on failure (missing native lib or fonts); callers catch and send the
/// embed without the chart.
/// </summary>
public static class WardogsGoldChartRenderer
{
    public const string FileName = "wardogs-gold.png";
    public const int WindowDays = 30;

    private const string BackgroundHex = "0d1017";
    private const string AxisColorHex  = "ffffff";
    private const string GridColorHex  = "ffd86b";
    private const string LineColorHex  = "ffd86b";

    private const int CanvasWidth  = 1800;
    private const int CanvasHeight = 600;
    private const int MarginLeft   = 95;
    private const int MarginRight  = 150;  // room for the latest-price label
    private const int MarginTop    = 70;
    private const int MarginBottom = 55;

    private const int TargetGridSteps = 6;
    private const int XAxisTickCount  = 6;

    /// <summary><see cref="Render"/>, or null (logged) if drawing fails.</summary>
    public static byte[]? TryRender(GoldSnapshot s, ILogger logger)
    {
        try { return Render(s); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to render the gold price chart");
            return null;
        }
    }

    public static byte[] Render(GoldSnapshot s)
    {
        var lastDay = s.Latest.Day;
        var firstDay = lastDay.AddDays(-(WindowDays - 1));
        var points = s.Days.Where(d => d.Day >= firstDay).ToList();

        var (step, yMax) = Scale(points.Max(p => p.Price));

        const float plotLeft   = MarginLeft;
        const float plotRight  = CanvasWidth - MarginRight;
        const float plotTop    = MarginTop;
        const float plotBottom = CanvasHeight - MarginBottom;
        const float plotWidth  = plotRight - plotLeft;
        const float plotHeight = plotBottom - plotTop;

        float XToPixel(DateOnly day) =>
            plotLeft + (day.DayNumber - firstDay.DayNumber) * plotWidth / (WindowDays - 1);
        float YToPixel(double price) => plotBottom - (float)(price / yMax) * plotHeight;

        using var surface = SKSurface.Create(new SKImageInfo(CanvasWidth, CanvasHeight));
        var canvas = surface.Canvas;
        canvas.Clear(SKColor.Parse(BackgroundHex));

        // Typefaces are not disposed: SKTypeface.Default is a shared singleton
        // (see MemberActivityChartRenderer).
        var titleTypeface = SKTypeface.FromFamilyName(null, SKFontStyle.Bold) ?? SKTypeface.Default;
        var bodyTypeface  = SKTypeface.FromFamilyName(null) ?? SKTypeface.Default;
        using var titleFont = new SKFont(titleTypeface, 22f);
        using var labelFont = new SKFont(bodyTypeface, 14f);
        using var priceFont = new SKFont(titleTypeface, 18f);
        var labelCenter = -(labelFont.Metrics.Ascent + labelFont.Metrics.Descent) / 2f;
        var priceCenter = -(priceFont.Metrics.Ascent + priceFont.Metrics.Descent) / 2f;

        var gold = SKColor.Parse(LineColorHex);
        using var textPaint = new SKPaint { Color = SKColor.Parse(AxisColorHex), IsAntialias = true };

        // ── Grid and price labels ──
        using (var gridPaint = new SKPaint
        {
            Color = SKColor.Parse(GridColorHex).WithAlpha(20),
            StrokeWidth = 1,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true,
        })
        {
            for (var v = 0L; v <= yMax; v += step)
            {
                var y = YToPixel(v);
                canvas.DrawLine(plotLeft, y, plotRight, y, gridPaint);
                var label = AxisLabel(v);
                canvas.DrawText(label, plotLeft - 10f - labelFont.MeasureText(label), y + labelCenter,
                    labelFont, textPaint);
            }
        }

        // ── Price line: glow, area fill, line, day markers ──
        using var line = new SKPath();
        line.MoveTo(XToPixel(points[0].Day), YToPixel(points[0].Price));
        foreach (var p in points.Skip(1))
            line.LineTo(XToPixel(p.Day), YToPixel(p.Price));

        if (points.Count > 1)
        {
            using (var glow = new SKPaint
            {
                Color = gold.WithAlpha(50), StrokeWidth = 11f, Style = SKPaintStyle.Stroke,
                StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true,
            })
            {
                canvas.DrawPath(line, glow);
            }

            using var area = new SKPath(line);
            area.LineTo(XToPixel(points[^1].Day), plotBottom);
            area.LineTo(XToPixel(points[0].Day), plotBottom);
            area.Close();
            using var fillShader = SKShader.CreateLinearGradient(
                new SKPoint(0, plotBottom), new SKPoint(0, plotTop),
                new[] { gold.WithAlpha(60), gold.WithAlpha(0) }, SKShaderTileMode.Clamp);
            using (var fill = new SKPaint { Shader = fillShader, Style = SKPaintStyle.Fill, IsAntialias = true })
            {
                canvas.DrawPath(area, fill);
            }

            using (var stroke = new SKPaint
            {
                Color = gold, StrokeWidth = 3f, Style = SKPaintStyle.Stroke,
                StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true,
            })
            {
                canvas.DrawPath(line, stroke);
            }
        }

        using (var dot = new SKPaint { Color = gold, Style = SKPaintStyle.Fill, IsAntialias = true })
        {
            foreach (var p in points)
                canvas.DrawCircle(XToPixel(p.Day), YToPixel(p.Price), 4f, dot);
        }

        // Latest day: a ringed marker and its price.
        var lastX = XToPixel(points[^1].Day);
        var lastY = YToPixel(points[^1].Price);
        using (var ring = new SKPaint
        {
            Color = SKColor.Parse(AxisColorHex), StrokeWidth = 2.5f, Style = SKPaintStyle.Stroke, IsAntialias = true,
        })
        using (var core = new SKPaint { Color = gold, Style = SKPaintStyle.Fill, IsAntialias = true })
        {
            canvas.DrawCircle(lastX, lastY, 8f, core);
            canvas.DrawCircle(lastX, lastY, 8f, ring);
        }
        canvas.DrawText(WardogsGold.Cash(points[^1].Price), lastX + 16f, lastY + priceCenter, priceFont, textPaint);

        // ── Date labels ──
        for (var t = 0; t < XAxisTickCount; t++)
        {
            var day = firstDay.AddDays((int)Math.Round((double)t / (XAxisTickCount - 1) * (WindowDays - 1)));
            var label = WardogsGold.ShortDate(day);
            canvas.DrawText(label, XToPixel(day) - labelFont.MeasureText(label) / 2f, plotBottom + 22f,
                labelFont, textPaint);
        }

        // ── Title ──
        var title = $"WARDOGS gold price: cash per gold bar, last {WindowDays} days";
        canvas.DrawText(title, (CanvasWidth - titleFont.MeasureText(title)) / 2f, 42f, titleFont, textPaint);

        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    /// <summary>
    /// A round grid step (1, 2, 2.5 or 5 × a power of ten) that splits the range
    /// into about <see cref="TargetGridSteps"/> lines, and the axis top: the first
    /// step at or above the highest price.
    /// </summary>
    public static (long Step, long Max) Scale(long highest)
    {
        if (highest <= 0) return (1, 1);
        var raw = (double)highest / TargetGridSteps;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var normalized = raw / magnitude;
        var nice = normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 2.5 ? 2.5 : normalized <= 5 ? 5 : 10;
        var step = Math.Max(1, (long)Math.Round(nice * magnitude));
        var max = (long)Math.Ceiling((double)highest / step) * step;
        return (step, max);
    }

    /// <summary>"$0", "$250k", "$1.25M"</summary>
    public static string AxisLabel(long value) => value switch
    {
        0 => "$0",
        >= 1_000_000 => "$" + (value / 1_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => "$" + (value / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => "$" + value.ToString(CultureInfo.InvariantCulture),
    };
}
