using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;

namespace L4D2Mods.Desktop;

public partial class MainWindow
{
    private DispatcherTimer? _updateTimer;
    private bool _closeAfterUpdateCancel;
    private bool _updateExit;
    private bool _disabledForUpdate;

    private void AttachUpdates(bool production)
    {
        var updates = _vm.Updates;
        updates.ShowDetails += OpenUpdateDetails;
        updates.NewNotice += ShowTrayUpdate;
        updates.OperationEnded += OnUpdateEnded;
        updates.PropertyChanged += OnUpdateStateChanged;
        _vm.UpdateReadyToExit += ExitForUpdate;
        if (production && System.Reflection.Assembly.GetEntryAssembly() == typeof(MainWindow).Assembly)
        {
            _updateTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                { Interval = TimeSpan.FromSeconds(8) };
            _updateTimer.Tick += OnUpdateTick;
            Loaded += StartUpdateTimer;
        }
        Closed += (_, _) =>
        {
            if (_updateTimer is not null)
            {
                _updateTimer.Stop();
                _updateTimer.Tick -= OnUpdateTick;
            }
            updates.ShowDetails -= OpenUpdateDetails;
            updates.NewNotice -= ShowTrayUpdate;
            updates.OperationEnded -= OnUpdateEnded;
            updates.PropertyChanged -= OnUpdateStateChanged;
            _vm.UpdateReadyToExit -= ExitForUpdate;
            updates.Shutdown();
        };
    }

    private void StartUpdateTimer(object sender, RoutedEventArgs e)
    {
        Loaded -= StartUpdateTimer;
        _updateTimer?.Start();
    }

    private async void OnUpdateTick(object? sender, EventArgs e)
    {
        if (_updateTimer is null) return;
        if ((System.Windows.Application.Current as App)?.StartupState.IsPendingUpdateHelperAlive() == true) return;
        _updateTimer.Interval = TimeSpan.FromMinutes(1);
        await _vm.Updates.TickAsync();
    }

    private void OnUpdateStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm.Updates.IsHandingOff == _disabledForUpdate) return;
        _disabledForUpdate = _vm.Updates.IsHandingOff;
        IsEnabled = !_disabledForUpdate;
        if (_trayIcon?.ContextMenuStrip is { } menu) menu.Enabled = IsEnabled;
    }

    private void OnUpdateEnded()
    {
        if (!_closeAfterUpdateCancel) return;
        _closeAfterUpdateCancel = false;
        Dispatcher.BeginInvoke(new Action(Close));
    }

    private void ExitForUpdate()
    {
        _updateExit = true;
        Close();
    }

    private void ShowTrayUpdate()
    {
        if (IsVisible && WindowState != WindowState.Minimized || _trayIcon is not { Visible: true } icon ||
            !_vm.CanNotifyAboutUpdates()) return;
        try
        {
            icon.ShowBalloonTip(5000, _vm.Updates.Notice,
                Loc.Pick("点击查看更新说明。", "Click to read the release notes."),
                System.Windows.Forms.ToolTipIcon.Info);
        }
        catch (SystemException) { /* The in-app notice remains available. */ }
    }

    private void OpenUpdateDetails()
    {
        if (_vm.IsAnyModalOpen || _vm.Updates.IsHandingOff || !IsLoaded) return;
        _vm.Updates.MarkDetailsViewed();
        RestoreWindow();
        _vm.ActiveSection = "Diagnostics";
        Dispatcher.InvokeAsync(() =>
        {
            if (IsLoaded && _vm.ActiveSection == "Diagnostics") SettingsWorkspace.GoToUpdates();
        }, DispatcherPriority.Loaded);
    }
}
