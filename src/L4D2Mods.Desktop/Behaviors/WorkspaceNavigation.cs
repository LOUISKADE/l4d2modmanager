using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using WpfScrollViewer = System.Windows.Controls.ScrollViewer;

namespace L4D2Mods.Desktop.Behaviors;

/// <summary>Keep nested virtualized lists usable inside small scrollable workspaces.</summary>
internal static class WorkspaceNavigation
{
    private static DependencyObject? Parent(DependencyObject element) => element switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(element),
        FrameworkContentElement content => content.Parent,
        _ => LogicalTreeHelper.GetParent(element),
    };

    internal static WpfScrollViewer? ScrollParent(DependencyObject? origin, int delta)
    {
        var first = true;
        for (var node = origin; node is not null; node = Parent(node))
        {
            if (node is not WpfScrollViewer viewer) continue;
            if (viewer.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                (delta > 0 ? viewer.VerticalOffset > 0.5 : viewer.VerticalOffset < viewer.ScrollableHeight - 0.5))
                return first ? null : viewer;
            first = false;
        }
        return null;
    }

    internal static void ForwardWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Handled || args.Delta == 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        var outer = ScrollParent(args.OriginalSource as DependencyObject, args.Delta);
        if (outer is null) return;
        args.Handled = true;
        outer.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent, Source = outer,
        });
    }

    internal static void Jump(WpfScrollViewer viewer, FrameworkElement destination)
    {
        if (!destination.IsVisible) return;
        var offset = destination.TranslatePoint(new System.Windows.Point(), viewer).Y + viewer.VerticalOffset;
        destination.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        if (viewer.ScrollableHeight > 0) viewer.ScrollToVerticalOffset(Math.Max(0, offset - 12));
    }

    internal static bool Cycle(WpfScrollViewer viewer, FrameworkElement first, FrameworkElement second)
    {
        if (!first.IsVisible || !second.IsVisible) return false;
        var secondIsActive = second.IsKeyboardFocusWithin || (!first.IsKeyboardFocusWithin
            && viewer.ScrollableHeight > 0
            && second.TranslatePoint(new System.Windows.Point(), viewer).Y < viewer.ViewportHeight / 2);
        Jump(viewer, secondIsActive ? first : second);
        return true;
    }
}
