using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfListBox = System.Windows.Controls.ListBox;

namespace L4D2Mods.Desktop.Behaviors;

/// <summary>
/// 列表与元素自动滚动入视口附加行为：
/// 支持命令面板跳转、键盘上下选择及程序化定位时将目标项滚入可见区域，兼容虚拟化列表。
/// </summary>
public static class ScrollIntoViewBehavior
{
    public static readonly DependencyProperty AutoScrollSelectedItemProperty =
        DependencyProperty.RegisterAttached(
            "AutoScrollSelectedItem",
            typeof(bool),
            typeof(ScrollIntoViewBehavior),
            new PropertyMetadata(false, OnAutoScrollSelectedItemChanged));

    public static readonly DependencyProperty TargetItemProperty =
        DependencyProperty.RegisterAttached(
            "TargetItem",
            typeof(object),
            typeof(ScrollIntoViewBehavior),
            new PropertyMetadata(null, OnTargetItemChanged));

    public static readonly DependencyProperty BringIntoViewWhenTrueProperty =
        DependencyProperty.RegisterAttached(
            "BringIntoViewWhenTrue",
            typeof(bool),
            typeof(ScrollIntoViewBehavior),
            new PropertyMetadata(false, OnBringIntoViewWhenTrueChanged));

    public static bool GetAutoScrollSelectedItem(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return (bool)obj.GetValue(AutoScrollSelectedItemProperty);
    }

    public static void SetAutoScrollSelectedItem(DependencyObject obj, bool value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.SetValue(AutoScrollSelectedItemProperty, value);
    }

    public static object? GetTargetItem(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return obj.GetValue(TargetItemProperty);
    }

    public static void SetTargetItem(DependencyObject obj, object? value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.SetValue(TargetItemProperty, value);
    }

    public static bool GetBringIntoViewWhenTrue(DependencyObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return (bool)obj.GetValue(BringIntoViewWhenTrueProperty);
    }

    public static void SetBringIntoViewWhenTrue(DependencyObject obj, bool value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        obj.SetValue(BringIntoViewWhenTrueProperty, value);
    }

    private static void OnAutoScrollSelectedItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not WpfListBox listBox)
        {
            return;
        }

        if (e.OldValue is true)
        {
            listBox.SelectionChanged -= OnListBoxSelectionChanged;
            listBox.Loaded -= OnListBoxLoaded;
        }

        if (e.NewValue is true)
        {
            listBox.SelectionChanged += OnListBoxSelectionChanged;
            listBox.Loaded += OnListBoxLoaded;
            if (listBox.SelectedItem is not null)
            {
                ScrollItem(listBox, listBox.SelectedItem);
            }
        }
    }

    private static void OnTargetItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WpfListBox listBox && e.NewValue is not null)
        {
            ScrollItem(listBox, e.NewValue);
        }
    }

    private static void OnBringIntoViewWhenTrueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || e.NewValue is not true)
        {
            return;
        }

        if (element.IsLoaded)
        {
            element.BringIntoView();
        }
        else
        {
            _ = element.Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(element.BringIntoView));
        }
    }

    private static void OnListBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is WpfListBox listBox && listBox.SelectedItem is not null)
        {
            ScrollItem(listBox, listBox.SelectedItem);
        }
    }

    private static void OnListBoxSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is WpfListBox listBox && listBox.SelectedItem is not null)
        {
            ScrollItem(listBox, listBox.SelectedItem);
        }
    }

    private static void ScrollItem(WpfListBox listBox, object item)
    {
        if (listBox.IsLoaded)
        {
            listBox.ScrollIntoView(item);
        }
        else
        {
            _ = listBox.Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(() =>
                {
                    if (ReferenceEquals(listBox.SelectedItem, item) || ReferenceEquals(GetTargetItem(listBox), item))
                    {
                        listBox.ScrollIntoView(item);
                    }
                }));
        }
    }
}
