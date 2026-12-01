using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FurtherAgent.Client;

internal sealed class ImagePreviewView : FrameworkElement
{
    private readonly Size pixels;
    private double scale;
    private Point origin;
    private Point dragStart, dragOrigin;

    public ImagePreviewView(BitmapSource source)
    {
        Source = source;
        pixels = new(source.PixelWidth, source.PixelHeight);
        ClipToBounds = true;
    }

    public BitmapSource Source { get; }
    private double FitScale(Size size) => Math.Min(size.Width / pixels.Width, size.Height / pixels.Height);
    private bool CanPan => scale > FitScale(RenderSize);
    private Rect ImageBounds => new(origin, new Size(pixels.Width * scale, pixels.Height * scale));

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        double fit = FitScale(RenderSize);
        if (fit <= 0) { scale = 0; return; }
        var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
        double previousFit = FitScale(sizeInfo.PreviousSize);
        if (scale <= previousFit || scale == 0)
        {
            scale = fit;
            Place(new Point());
        }
        else
        {
            var previousCenter = new Point(sizeInfo.PreviousSize.Width / 2, sizeInfo.PreviousSize.Height / 2);
            ResizeImage(previousCenter, center, Math.Clamp(scale, fit, MaximumScale(fit)));
        }
    }

    private static double MaximumScale(double fit) => Math.Max(fit, 1) * 8;

    private void ZoomAt(Point pointer, int wheelDelta)
    {
        double fit = FitScale(RenderSize);
        if (fit <= 0 || scale <= 0) return;
        double next = Math.Clamp(scale * Math.Pow(1.25, wheelDelta / 120d), fit, MaximumScale(fit));
        if (next != scale) ResizeImage(pointer, pointer, next);
    }

    private void ResizeImage(Point anchor, Point target, double next)
    {
        Vector imageOffset = (anchor - origin) * (next / scale);
        scale = next;
        Place(target - imageOffset);
    }

    private void Place(Point requested)
    {
        static double Constrain(double offset, double visible, double image) => image <= visible
            ? (visible - image) / 2 : Math.Clamp(offset, visible - image, 0);
        origin = new(Constrain(requested.X, RenderSize.Width, pixels.Width * scale),
            Constrain(requested.Y, RenderSize.Height, pixels.Height * scale));
        Cursor = CanPan ? Cursors.SizeAll : null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (scale > 0) drawingContext.DrawImage(Source, ImageBounds);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        ZoomAt(e.GetPosition(this), e.Delta);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!CanPan || !CaptureMouse()) return;
        dragStart = e.GetPosition(this);
        dragOrigin = origin;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;
        if (e.LeftButton == MouseButtonState.Pressed) Place(dragOrigin + (e.GetPosition(this) - dragStart));
        else ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        e.Handled = true;
    }
}
