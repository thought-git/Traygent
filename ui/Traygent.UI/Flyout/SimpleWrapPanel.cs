using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Traygent.UI.Flyout;

/// <summary>
/// Lightweight WinUI 3 wrapping flow panel so component action buttons automatically wrap to
/// additional rows instead of overflowing the card width across DPIs and long locales.
/// </summary>
internal sealed class SimpleWrapPanel : Panel
{
    public double HorizontalSpacing { get; set; } = 6;
    public double VerticalSpacing { get; set; } = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxW = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? 340.0
            : availableSize.Width;

        double lineW = 0, lineH = 0, totalH = 0, maxLineW = 0;
        var infinite = new Size(maxW, double.PositiveInfinity);

        foreach (var child in Children)
        {
            child.Measure(infinite);
            var sz = child.DesiredSize;
            var nextW = lineW > 0 ? lineW + HorizontalSpacing + sz.Width : sz.Width;
            if (lineW > 0 && nextW > maxW)
            {
                maxLineW = Math.Max(maxLineW, lineW);
                totalH += lineH + VerticalSpacing;
                lineW = sz.Width;
                lineH = sz.Height;
            }
            else
            {
                lineW = nextW;
                lineH = Math.Max(lineH, sz.Height);
            }
        }

        if (lineW > 0)
        {
            maxLineW = Math.Max(maxLineW, lineW);
            totalH += lineH;
        }
        return new Size(maxLineW, totalH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var maxW = finalSize.Width > 0 ? finalSize.Width : 340.0;
        double x = 0, y = 0, lineH = 0;

        foreach (var child in Children)
        {
            var sz = child.DesiredSize;
            if (x > 0 && x + sz.Width > maxW)
            {
                x = 0;
                y += lineH + VerticalSpacing;
                lineH = 0;
            }
            child.Arrange(new Rect(x, y, sz.Width, sz.Height));
            x += sz.Width + HorizontalSpacing;
            lineH = Math.Max(lineH, sz.Height);
        }
        return new Size(maxW, y + lineH);
    }
}
