using System.Windows;
using System.Windows.Controls;

namespace L4D2Mods.Desktop.Controls;

/// <summary>Build the page on first activation and retain its controls, bindings and scroll state.</summary>
public sealed class DeferredView : Decorator
{
    public Type? ViewType { get; set; }

    public static readonly DependencyProperty ActiveProperty = DependencyProperty.Register(
        nameof(Active), typeof(bool), typeof(DeferredView),
        new PropertyMetadata(false, (sender, args) =>
        {
            var host = (DeferredView)sender;
            if (args.NewValue is true) host.EnsureView();
            host.Visibility = args.NewValue is true ? Visibility.Visible : Visibility.Collapsed;
        }));

    public bool Active
    {
        get => (bool)GetValue(ActiveProperty);
        set => SetValue(ActiveProperty, value);
    }

    // Visibility can briefly be true while WPF attaches to the presentation source.
    // Only the workspace selection may request construction.
    public DeferredView() => Visibility = Visibility.Collapsed;

    // Keyboard navigation can request a field before the visibility binding has been delivered.
    internal UIElement EnsureView()
    {
        if (Child is null)
        {
            if (ViewType is null || !typeof(System.Windows.Controls.UserControl).IsAssignableFrom(ViewType))
                throw new InvalidOperationException("Expected a WPF user control.");
            Child = (UIElement)Activator.CreateInstance(ViewType)!;
        }
        return Child;
    }
}
