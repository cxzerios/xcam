using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace XCam.UI;

public static class Motion
{
    public static readonly DependencyProperty PressFeedbackProperty = DependencyProperty.RegisterAttached(
        "PressFeedback", typeof(bool), typeof(Motion), new PropertyMetadata(false, Attach));
    public static bool GetPressFeedback(DependencyObject element) => (bool)element.GetValue(PressFeedbackProperty);
    public static void SetPressFeedback(DependencyObject element, bool value) => element.SetValue(PressFeedbackProperty, value);
    private static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    private static void Attach(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not ButtonBase button) return;
        button.PreviewMouseLeftButtonDown -= Down;
        button.PreviewMouseLeftButtonUp -= Up;
        button.LostMouseCapture -= Up;
        button.MouseLeave -= Up;
        if (!(bool)args.NewValue) return;
        button.PreviewMouseLeftButtonDown += Down;
        button.PreviewMouseLeftButtonUp += Up;
        button.LostMouseCapture += Up;
        button.MouseLeave += Up;
    }

    // Pointer feedback only. Keyboard activation never waits for an animation.
    private static void Down(object sender, MouseButtonEventArgs e) { if (e.StylusDevice == null) Scale((ButtonBase)sender, 0.97, 100); }
    private static void Up(object sender, MouseEventArgs e) => Scale((ButtonBase)sender, 1, 160);
    private static void Scale(ButtonBase button, double target, int milliseconds)
    {
        if (!Enabled)
        {
            if (button.RenderTransform is ScaleTransform previous)
            {
                previous.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                previous.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                previous.ScaleX = previous.ScaleY = 1;
            }
            return;
        }
        if (button.RenderTransform is not ScaleTransform)
        {
            button.RenderTransform = new ScaleTransform(1, 1);
            button.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        var scale = (ScaleTransform)button.RenderTransform;
        Animate(scale, ScaleTransform.ScaleXProperty, target, milliseconds);
        Animate(scale, ScaleTransform.ScaleYProperty, target, milliseconds);
    }

    private static void Animate(Animatable target, DependencyProperty property, double destination, int milliseconds)
    {
        double start = (double)target.GetValue(property);
        target.SetValue(property, destination);
        var frames = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(milliseconds), FillBehavior = FillBehavior.Stop };
        frames.KeyFrames.Add(new LinearDoubleKeyFrame(start, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        frames.KeyFrames.Add(new SplineDoubleKeyFrame(destination, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)), new KeySpline(0.23, 1, 0.32, 1)));
        target.BeginAnimation(property, frames, HandoffBehavior.SnapshotAndReplace);
    }

    public static void Reveal(FrameworkElement element)
    {
        // Occasional screen/state entry: 220ms to make the change legible.
        // Reduced motion gets a short fade with no positional movement.
        var opacity = new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(Enabled ? 220 : 120)) { FillBehavior = FillBehavior.Stop };
        element.BeginAnimation(UIElement.OpacityProperty, opacity, HandoffBehavior.SnapshotAndReplace);
        if (!Enabled) return;
        var translation = new TranslateTransform(0, 8);
        element.RenderTransform = translation;
        Animate(translation, TranslateTransform.YProperty, 0, 220);
    }
}
