namespace L4D2Mods.Desktop.Views.Modals;

public partial class OverrideConfirmDialog : System.Windows.Controls.UserControl
{
    public OverrideConfirmDialog()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            FileDetails.IsExpanded = false;
            ReviewScroller.ScrollToHome();
        };
        FileDetails.Expanded += (_, _) =>
        {
            // After layout, reveal the beginning of the list while keeping the warning in view.
            Dispatcher.InvokeAsync(() =>
            {
                if (!IsVisible || !FileDetails.IsExpanded) return;
                var height = Math.Min(FileDetails.ActualHeight, ReviewScroller.ViewportHeight / 2);
                FileDetails.BringIntoView(new System.Windows.Rect(0, 0, 1, height));
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        };
    }
}
