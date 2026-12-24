using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DspUpdater;

/// <summary>
/// 같은 폭의 열. UniformGrid와 달리 열 위치를 내용이 아니라 받은 폭만으로 정하고 화면 픽셀에 맞춤:
/// 한 줄의 폭이 바뀌어도(마우스를 올림, 값 고침) 다른 열이 움직이지 않음
/// </summary>
public sealed class EvenColumns : Panel
{
    private double ColumnWidth(double width)
    {
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return Math.Floor(width / Math.Max(1, InternalChildren.Count) * dpi + 0.001) / dpi;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : ColumnWidth(availableSize.Width);
        double height = 0, widest = 0;
        foreach (UIElement c in InternalChildren)
        {
            c.Measure(new Size(w, availableSize.Height));
            height = Math.Max(height, c.DesiredSize.Height);
            widest = Math.Max(widest, c.DesiredSize.Width);
        }
        return new Size(double.IsInfinity(w) ? widest * InternalChildren.Count : 0, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double w = ColumnWidth(finalSize.Width), x = 0;
        foreach (UIElement c in InternalChildren)
        {
            c.Arrange(new Rect(x, 0, w, finalSize.Height));
            x += w;
        }
        return finalSize;
    }
}
