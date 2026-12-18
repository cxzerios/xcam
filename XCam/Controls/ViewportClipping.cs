using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace XCam.Controls;

internal static class ViewportClipping
{
    // Native video windows and Popups do not inherit WPF ancestor clipping.
    // Return the visible rectangle in the element's own DIP coordinates.
    internal static Rect VisibleBounds(FrameworkElement element)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return Rect.Empty;
        var bounds = new Rect(element.RenderSize);
        for (DependencyObject? parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not FrameworkElement ancestor || (!ancestor.ClipToBounds && ancestor is not ScrollContentPresenter)) continue;
            bounds.Intersect(ancestor.TransformToDescendant(element).TransformBounds(new Rect(ancestor.RenderSize)));
            if (bounds.IsEmpty) break;
        }
        return bounds;
    }
}
