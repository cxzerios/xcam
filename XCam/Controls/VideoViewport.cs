using System.Windows;
using XCam.Models;

namespace XCam.Controls;

internal sealed class VideoViewport
{
    internal const double MaximumZoom = 8;
    internal VideoView View { get; private set; } = new();
    private Size viewport = new(1, 1), image = new(16, 9);
    internal Rect ImageBounds
    {
        get
        {
            double scale = Math.Min(viewport.Width / image.Width, viewport.Height / image.Height) * View.Zoom;
            double width = image.Width * scale, height = image.Height * scale;
            return new Rect(viewport.Width / 2 - View.CenterX * width, viewport.Height / 2 - View.CenterY * height, width, height);
        }
    }

    internal void Resize(Size size, Size? source = null)
    {
        if (size.Width > 0 && size.Height > 0) viewport = size;
        if (source is { Width: > 0, Height: > 0 } value) image = value;
        Constrain();
    }
    internal void Reset() => View = new();
    internal void ZoomAt(Point pointer, double wheelSteps)
    {
        if (!double.IsFinite(wheelSteps) || !double.IsFinite(pointer.X) || !double.IsFinite(pointer.Y)) return;
        Rect before = ImageBounds;
        pointer = new Point(Math.Clamp(pointer.X, Math.Max(0, before.Left), Math.Min(viewport.Width, before.Right)),
            Math.Clamp(pointer.Y, Math.Max(0, before.Top), Math.Min(viewport.Height, before.Bottom)));
        double zoom = Math.Clamp(View.Zoom * Math.Pow(1.2, Math.Clamp(wheelSteps, -100, 100)), 1, MaximumZoom);
        if (zoom <= 1.001) { Reset(); return; }
        double ratio = zoom / View.Zoom;
        View = new(zoom, (pointer.X - before.Left) / before.Width + (viewport.Width / 2 - pointer.X) / (before.Width * ratio),
            (pointer.Y - before.Top) / before.Height + (viewport.Height / 2 - pointer.Y) / (before.Height * ratio));
        Constrain();
    }
    internal void Drag(Vector distance)
    {
        Rect bounds = ImageBounds;
        View = View with { CenterX = View.CenterX - distance.X / bounds.Width, CenterY = View.CenterY - distance.Y / bounds.Height };
        Constrain();
    }
    private void Constrain()
    {
        Rect bounds = ImageBounds;
        double x = Math.Min(0.5, viewport.Width / (2 * bounds.Width)), y = Math.Min(0.5, viewport.Height / (2 * bounds.Height));
        View = View with { CenterX = Math.Clamp(View.CenterX, x, 1 - x), CenterY = Math.Clamp(View.CenterY, y, 1 - y) };
    }
}
