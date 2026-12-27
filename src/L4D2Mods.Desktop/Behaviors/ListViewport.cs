using System.Windows;
using System.Windows.Controls;
using ListBox = System.Windows.Controls.ListBox;

namespace L4D2Mods.Desktop.Behaviors;

/// <summary>Publish the horizontal viewport once per list, independent of recycled rows' cached widths.</summary>
public static class ListViewport
{
    public static readonly DependencyProperty TrackProperty = DependencyProperty.RegisterAttached(
        "Track", typeof(bool), typeof(ListViewport), new PropertyMetadata(false, OnTrackChanged));

    private static readonly DependencyPropertyKey ContentWidthKey = DependencyProperty.RegisterAttachedReadOnly(
        "ContentWidth", typeof(double), typeof(ListViewport), new PropertyMetadata(double.NaN));
    private static readonly DependencyPropertyKey HeaderWidthKey = DependencyProperty.RegisterAttachedReadOnly(
        "HeaderWidth", typeof(double), typeof(ListViewport), new PropertyMetadata(double.NaN));

    public static readonly DependencyProperty ContentWidthProperty = ContentWidthKey.DependencyProperty;
    public static readonly DependencyProperty HeaderWidthProperty = HeaderWidthKey.DependencyProperty;

    public static bool GetTrack(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (bool)element.GetValue(TrackProperty);
    }

    public static void SetTrack(DependencyObject element, bool value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(TrackProperty, value);
    }

    public static double GetContentWidth(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (double)element.GetValue(ContentWidthProperty);
    }

    public static double GetHeaderWidth(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (double)element.GetValue(HeaderWidthProperty);
    }

    private static void OnTrackChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not ListBox list) return;
        if ((bool)args.NewValue)
            list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnViewportChanged));
        else
        {
            list.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnViewportChanged));
            list.ClearValue(ContentWidthKey);
            list.ClearValue(HeaderWidthKey);
        }
    }

    private static void OnViewportChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.ViewportWidthChange == 0 || args.ViewportWidth <= 0 ||
            args.OriginalSource is not ScrollViewer viewer || viewer.TemplatedParent != sender) return;
        var list = (ListBox)sender;
        list.SetValue(ContentWidthKey, args.ViewportWidth);
        // Headers live outside the list template, so include the theme's actual inset in their width.
        var right = viewer.TranslatePoint(new System.Windows.Point(args.ViewportWidth + viewer.Padding.Left, 0), list);
        list.SetValue(HeaderWidthKey, right.X);
    }
}
