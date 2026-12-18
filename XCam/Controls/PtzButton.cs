using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace XCam.Controls;

public sealed class PtzButton : RepeatButton
{
    public static readonly RoutedEvent ReleasedEvent = EventManager.RegisterRoutedEvent(
        nameof(Released), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(PtzButton));
    public event RoutedEventHandler Released { add => AddHandler(ReleasedEvent, value); remove => RemoveHandler(ReleasedEvent, value); }

    public PtzButton()
    {
        // Keep the existing WPF theme and pressed feedback. ClickMode.Press
        // sends the first request on pointer/key down, never on release.
        SetResourceReference(StyleProperty, typeof(RepeatButton));
        ClickMode = System.Windows.Controls.ClickMode.Press; Delay = 300; Interval = 300;
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsPressedProperty && e.OldValue is true && e.NewValue is false)
            RaiseEvent(new RoutedEventArgs(ReleasedEvent, this));
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    { base.OnLostMouseCapture(e); RaiseEvent(new RoutedEventArgs(ReleasedEvent, this)); }
}
