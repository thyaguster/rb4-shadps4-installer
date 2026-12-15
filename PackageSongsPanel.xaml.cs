using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RB4ShadPS4Installer;

public partial class PackageSongsPanel : UserControl
{
    public static readonly RoutedEvent SongSelectionChangedEvent = EventManager.RegisterRoutedEvent(
        nameof(SongSelectionChanged), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(PackageSongsPanel));
    public event RoutedEventHandler SongSelectionChanged
    {
        add => AddHandler(SongSelectionChangedEvent, value);
        remove => RemoveHandler(SongSelectionChangedEvent, value);
    }
    private void SongSelectionChangedHandler(object sender, RoutedEventArgs e) => RaiseEvent(new RoutedEventArgs(SongSelectionChangedEvent, this));
    public PackageSongsPanel() => InitializeComponent();
    private void ForwardWheelAtEdge(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll || !(e.Delta > 0 && scroll.VerticalOffset <= 0 || e.Delta < 0 && scroll.VerticalOffset >= scroll.ScrollableHeight)) return;
        e.Handled = true;
        RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = this });
    }
}
