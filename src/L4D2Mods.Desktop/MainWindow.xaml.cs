using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfTextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;

namespace L4D2Mods.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DpiService _dpiService = new();
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _closeRequested;
    internal bool? InitialLoadSucceeded { get; private set; }
    private IInputElement? _focusBeforeModal;

    public MainWindow()
        : this(new MainViewModel(), enableAutoLoad: true, enableTrayIcon: true)
    {
        (System.Windows.Application.Current as App)?.ObserveFirstFrame(this);
    }

    internal MainWindow(MainViewModel viewModel, bool enableAutoLoad = true, bool enableTrayIcon = true)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _vm;

        _dpiService.Attach(this);
        PreviewMouseWheel += Behaviors.WorkspaceNavigation.ForwardWheel;
        _vm.PreviewModeService.AttachWindow(this);

        AttachDisplayTracking();
        _vm.UpdateViewportSize(ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);
        if (enableTrayIcon)
        {
            SetupTrayIcon();
        }

        RootFrameBorder.SizeChanged += (_, e) => _vm.UpdateViewportSize(e.NewSize.Width, e.NewSize.Height);
        StateChanged += OnWindowStateChanged;
        AttachUpdates(enableAutoLoad);
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.CrashPopupRequested += OnCrashPopupRequested;
        Loaded += async (_, _) =>
        {
            try
            {
                _vm.UpdateViewportSize(RootFrameBorder.ActualWidth, RootFrameBorder.ActualHeight);
                UpdateMaximizeStateVisual();
                ReconcileDisplay(initial: false);
                VerifyAttributionAndWatermarks();
                if (enableAutoLoad)
                {
                    _vm.StartGameMonitor();
                    InitialLoadSucceeded = await _vm.LoadForStartupAsync(null);
                }
            }
            catch (Exception ex)
            {
                InitialLoadSucceeded = false;
                _vm.DiagnosticLogs.Add($"[startup] {ex.GetType().Name}: {ex.Message}");
                _vm.ShowToast(Loc.Pick("初始化失败，请查看诊断日志并刷新。", "Startup failed. Check diagnostics and refresh."), "error");
            }
        };
        Closed += (_, _) =>
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.CrashPopupRequested -= OnCrashPopupRequested;
            PreviewMouseWheel -= Behaviors.WorkspaceNavigation.ForwardWheel;
            (_vm.Activity as ActivityLogService)?.FlushNow();
            _vm.ShutdownOnExit();
            DisposeTrayIcon();
        };
    }

    private void OnCrashPopupRequested()
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.Invoke(RestoreWindow);
    }

    private void VerifyAttributionAndWatermarks()
    {
        var navMark = NavRailHost?.FindName("NavWatermarkText") as System.Windows.Controls.TextBlock;
        var stageMark = WorkspaceWatermarkText;
        var intact = AppAttributionGuard.VerifyRuntimeIntegrity()
                     && AppAttributionGuard.VerifyVisualWatermarks(navMark, stageMark);
        if (!intact && TamperAlertBanner is not null && TamperAlertMessage is not null)
        {
            TamperAlertMessage.Text = AppAttributionGuard.CurrentTamperAlertText;
            TamperAlertBanner.Visibility = Visibility.Visible;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentLanguage))
        {
            RefreshTrayText();
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.CanLaunchGame) or nameof(MainViewModel.IsAnyModalOpen)
            or nameof(MainViewModel.LaunchGameToolTip))
            RefreshTrayLaunch();

        if (e.PropertyName is nameof(MainViewModel.IsBusy) or nameof(MainViewModel.IsGameRunning)
            or nameof(MainViewModel.IsAnyModalOpen) or nameof(MainViewModel.IsLaunchPending))
            _vm.Updates.TryNotify();

        if (e.PropertyName == nameof(MainViewModel.IsPrefetching))
        {
            if (_closeRequested && !_vm.IsPrefetching)
            {
                _closeRequested = false;
                Dispatcher.BeginInvoke(new Action(Close));
            }

            return;
        }

        if (e.PropertyName is not (nameof(MainViewModel.IsProfileEditorOpen)
            or nameof(MainViewModel.IsOverrideConfirmOpen)
            or nameof(MainViewModel.IsCrashDialogOpen)
            or nameof(MainViewModel.IsStartupRecoveryDialogOpen)
            or nameof(MainViewModel.IsConfirmOpen)
            or nameof(MainViewModel.IsCommandPaletteOpen)))
        {
            return;
        }

        if (_vm.IsAnyModalOpen)
        {
            DropOverlayView?.Hide();
            _focusBeforeModal ??= Keyboard.FocusedElement;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusTopMostModal));
        }
        else if (_focusBeforeModal is not null)
        {
            var previous = _focusBeforeModal;
            _focusBeforeModal = null;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (previous is UIElement { IsEnabled: true, IsVisible: true })
                {
                    Keyboard.Focus(previous);
                }
            }));
        }
    }

    private void FocusTopMostModal()
    {
        ModalHostView?.FocusTopMost(_vm);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_updateExit)
        {
            base.OnClosing(e);
            return;
        }
        if (_vm.Updates.IsHandingOff || _vm.Updates.IsTransferring)
        {
            e.Cancel = true;
            if (!_vm.Updates.IsHandingOff)
            {
                _closeAfterUpdateCancel = true;
                _vm.Updates.CancelCommand.Execute(null);
            }
            return;
        }
        // 预下载会先改 addonlist 再落 VPK；直接关进程可能留下临时文件和悬空配置。
        // 先取消并等待下载流程完成 finally 清理，再真正关闭窗口。
        if (_vm.IsPrefetching)
        {
            e.Cancel = true;
            if (!_closeRequested)
            {
                _closeRequested = true;
                _vm.CancelPrefetchCommand.Execute(null);
                _vm.ShowToast(Loc.Pick("正在安全取消下载并清理临时文件，完成后自动关闭…",
                    "Canceling downloads and cleaning up temporary files before closing…"), "info");
            }

            return;
        }

        // 真正退出前取消在途草稿预检，并对尚未落盘的工作区与活动日志做最后一次刷盘（最小化到托盘不走本路径）。
        if (_vm.IsDraftPreviewRunning)
        {
            _vm.CancelDraftConflictPreviewCommand.Execute(null);
        }
        var allowStartupTimeoutClose = InitialLoadSucceeded is null &&
            (System.Windows.Application.Current as App)?.StartupState.IsPendingUpdateHelperAlive() == true;
        if (_vm.IsBusy && !_vm.IsDraftPreviewRunning && !allowStartupTimeoutClose &&
            (!_vm.IsAnyModalOpen || _vm.IsStartupRecoveryDialogOpen))
        {
            e.Cancel = true;
            _vm.ShowToast(Loc.Pick("正在处理文件，请等操作结束后再退出。", "Please wait for the current operation before closing."), "warning");
            return;
        }

        (_vm.Activity as ActivityLogService)?.FlushNow();
        _vm.FlushWorkspaceBeforeExit();
        base.OnClosing(e);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized) return;
        _restoreState = WindowState;
        UpdateMaximizeStateVisual();
        ScheduleDisplayCheck();
    }

    /// <summary>
    /// 基于系统缩放边框厚度推导最大化视觉补偿外边距（§6.5，异常或零值时回退 8 DIP），
    /// 避免 100/125/150% 及混合 DPI 下标题栏与底部区域被屏幕边缘或任务栏裁切。
    /// </summary>
    internal static Thickness ComputeMaximizeCompensationMargin()
    {
        try
        {
            var resize = SystemParameters.WindowResizeBorderThickness;
            var fixedH = SystemParameters.FixedFrameHorizontalBorderHeight;
            var fixedV = SystemParameters.FixedFrameVerticalBorderWidth;

            var left = ClampCompensation(resize.Left + fixedV);
            var top = ClampCompensation(resize.Top + fixedH);
            var right = ClampCompensation(resize.Right + fixedV);
            var bottom = ClampCompensation(resize.Bottom + fixedH);
            return new Thickness(left, top, right, bottom);
        }
        catch
        {
            return new Thickness(8);
        }
    }

    private static double ClampCompensation(double rawDip)
    {
        if (double.IsNaN(rawDip) || double.IsInfinity(rawDip) || rawDip <= 0)
        {
            return 8.0;
        }

        return Math.Clamp(rawDip, 6.0, 12.0);
    }

    private void UpdateMaximizeStateVisual()
    {
        if (RootFrameBorder is null)
        {
            return;
        }

        var isMaximized = WindowState == WindowState.Maximized;
        if (isMaximized)
        {
            RootFrameBorder.Margin = ComputeMaximizeCompensationMargin();
            RootFrameBorder.BorderThickness = new Thickness(0);
        }
        else
        {
            RootFrameBorder.Margin = new Thickness(0);
            RootFrameBorder.SetResourceReference(System.Windows.Controls.Border.BorderThicknessProperty, "Dpi.Hairline");
        }

        TitleBarHost?.UpdateMaximizedState(isMaximized);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        // 最小化到任务栏/托盘并非退出，不取消工作状态也不触发退出清理。
        WindowState = WindowState.Minimized;
    }

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private static Icon LoadCustomAppIcon()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                var extracted = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (extracted is not null) return extracted;
            }
        }
        catch
        {
            // fallback below
        }

        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using var s = streamInfo.Stream;
                return new Icon(s);
            }
        }
        catch
        {
            // fallback below
        }

        return SystemIcons.Shield;
    }

    private void RefreshTrayText()
    {
        if (_trayIcon?.ContextMenuStrip is not { } menu) return;
        _trayIcon.Text = Loc.Pick($"L4D2 安全屋 MOD 管理器 {AppVersionInfo.DisplayTag}",
            $"L4D2 Safehouse Mod Manager {AppVersionInfo.DisplayTag}");
        menu.Items[0].Text = Loc.Pick("显示主窗口", "Show main window");
        menu.Items[1].Text = Loc.Pick("启动 Left 4 Dead 2", "Launch Left 4 Dead 2");
        menu.Items[3].Text = Loc.Pick("退出", "Exit");
        RefreshTrayLaunch();
    }

    private void RefreshTrayLaunch()
    {
        if (_trayIcon?.ContextMenuStrip is not { } menu) return;
        menu.Items[1].Enabled = !_vm.IsAnyModalOpen && _vm.CanLaunchGame;
        menu.Items[1].ToolTipText = _vm.IsAnyModalOpen
            ? Loc.Pick("请先关闭当前对话框。", "Close the open dialog first.")
            : _vm.LaunchGameToolTip;
    }

    internal void RequestShellLaunch()
    {
        // Recheck after dispatch: the tray menu can outlive the state in which it opened.
        if (_vm.IsAnyModalOpen)
        {
            FocusTopMostModal();
            return;
        }
        if (!_vm.CanLaunchGame)
        {
            _vm.ShowToast(_vm.LaunchGameToolTip, "warning");
            return;
        }
        if (_vm.LaunchGameCommand.CanExecute(null)) _vm.LaunchGameCommand.Execute(null);
    }

    internal void SetupTrayIcon(bool visible = true)
    {
        if (_trayIcon is not null) return;
        try
        {
            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add(string.Empty, null, (_, _) => Dispatcher.Invoke(RestoreWindow));
            menu.Items.Add(string.Empty, null, (_, _) => Dispatcher.Invoke(RequestShellLaunch));
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(string.Empty, null, (_, _) => Dispatcher.Invoke(Close));

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = LoadCustomAppIcon(),
                ContextMenuStrip = menu,
            };
            RefreshTrayText();
            _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreWindow);
            _trayIcon.BalloonTipClicked += (_, _) => Dispatcher.Invoke(OpenUpdateDetails);
            _trayIcon.Visible = visible;
        }
        catch
        {
            // 托盘初始化失败不影响主窗口使用
        }
    }

    private void RestoreWindow()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = _restoreState;
        }

        Show();
        ScheduleDisplayCheck();
        Activate();
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.ContextMenuStrip?.Dispose();
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }

    private static bool TryExtractSupportedPackFile(WpfDragEventArgs e, out string? filePath)
    {
        filePath = null;
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            return false;
        }

        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            return false;
        }

        var first = files[0];
        if (Path.GetExtension(first).ToLowerInvariant() is ".l4d2pack" or ".json")
        {
            filePath = first;
            return true;
        }

        return false;
    }

    private static string? TryFormatFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            return info.Length >= 1024L * 1024 * 1024
                ? $"{info.Length / 1024.0 / 1024.0 / 1024.0:F2} GB"
                : info.Length >= 1024L * 1024
                    ? $"{info.Length / 1024.0 / 1024.0:F1} MB"
                    : $"{Math.Max(1, info.Length / 1024.0):F0} KB";
        }
        catch
        {
            return null;
        }
    }

    private void OnWindowDragEnter(object sender, WpfDragEventArgs e)
    {
        HandleWindowDrag(e);
    }

    private void OnWindowDragOver(object sender, WpfDragEventArgs e)
    {
        HandleWindowDrag(e);
    }

    private void HandleWindowDrag(WpfDragEventArgs e)
    {
        if (_vm.IsAnyModalOpen)
        {
            DropOverlayView?.Hide();
            e.Effects = WpfDragDropEffects.None;
            e.Handled = true;
            return;
        }

        try
        {
            if (TryExtractSupportedPackFile(e, out var filePath) && filePath is not null)
            {
                e.Effects = WpfDragDropEffects.Copy;
                DropOverlayView?.Show(Path.GetFileName(filePath), TryFormatFileSize(filePath));
                e.Handled = true;
                return;
            }
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // An external drag source can go away while WPF requests the file list.
        }
        DropOverlayView?.Hide();
        e.Effects = WpfDragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, WpfDragEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
        {
            DropOverlayView?.Hide();
        }
    }

    private async void OnWindowDrop(object sender, WpfDragEventArgs e)
    {
        DropOverlayView?.Hide();
        if (_vm.IsAnyModalOpen) return;
        if (_vm.IsBusy)
        {
            _vm.ShowToast(Loc.Pick("请在当前任务结束后再拖入文件。", "Wait for the current task before dropping files."), "warning");
            return;
        }
        try
        {
            if (TryExtractSupportedPackFile(e, out var first) && first is not null)
            {
                await _vm.LoadPackForImportAsync(first);
            }
            else
            {
                _vm.ShowToast(Loc.Pick("请拖入 .l4d2pack 或 .l4d2mods.json 联机包。",
                    "Drop a .l4d2pack or .l4d2mods.json mod pack."), "warning");
            }
        }
        catch (Exception ex)
        {
            _vm.DiagnosticLogs.Add($"[drop] {ex.GetType().Name}: {ex.Message}");
            _vm.ShowToast(Loc.Pick("无法读取拖入的联机包，请检查文件并重试。", "Could not read the dropped pack. Check the file and retry."), "error");
        }
    }

    internal bool TryNavigateWorkspace(Key key, ModifierKeys modifiers)
    {
        if (_vm.IsAnyModalOpen) return false;
        if (modifiers == ModifierKeys.Control)
        {
            var page = key switch
            {
                Key.D1 or Key.NumPad1 => "Home",
                Key.D2 or Key.NumPad2 => "Mods",
                Key.D3 or Key.NumPad3 => "Conflicts",
                Key.D4 or Key.NumPad4 => "Profiles",
                Key.D5 or Key.NumPad5 => "Diagnostics",
                _ => null,
            };
            if (page is null) return false;
            _vm.ActiveSection = page;
            return true;
        }

        if (key != Key.F6 || modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return false;
        return _vm.ActiveSection switch
        {
            "Conflicts" => ConflictWorkspace.CyclePane(),
            "Profiles" => ShareWorkspace.CyclePane(),
            "Diagnostics" => SettingsWorkspace.CyclePane(),
            "Mods" => LibraryViewHost.CyclePane(),
            _ => false,
        };
    }

    internal System.Windows.Controls.TextBox ResolveWorkspaceSearch()
    {
        if (_vm.ActiveSection == "Conflicts") return ConflictWorkspace.ConflictSearchInput;
        if (_vm.ActiveSection == "Profiles")
        {
            if (_vm.ShareSubTab == "Export") return ShareWorkspace.ExportSearchBox;
            if (_vm.HasImportItems) return ShareWorkspace.ImportSearchBox;
            if (!_vm.HasLoadedPack) return ShareWorkspace.QuickImportInput;
        }
        _vm.ActiveSection = "Mods";
        if (_vm.IsCompactWindow) _vm.IsLibraryDrawerOpen = false;
        return LibraryViewHost.SearchBox;
    }

    private void OnWindowPreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (TryNavigateWorkspace(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            return;
        }
        if (_vm.IsAnyModalOpen)
        {
            // 遮罩期间仅放行 Esc 逐层关模态（及命令面板开启时再次 Ctrl+K 收起），阻断其余全局快捷键
            if (e.Key == Key.Escape)
            {
                _vm.CloseTopModal();
                e.Handled = true;
            }
            else if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control && _vm.IsCommandPaletteOpen && !_vm.IsConfirmOpen)
            {
                _vm.Palette.Close();
                e.Handled = true;
            }

            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_vm.IsBackgroundStatusPopoverOpen)
            {
                _vm.CloseBackgroundStatusPopoverCommand.Execute(null);
                e.Handled = true;
            }
            else if (_vm.PendingChanges.IsExpanded)
            {
                _vm.PendingChanges.CollapseCommand.Execute(null);
                e.Handled = true;
            }
            else if (_vm.ActiveSection == "Mods" && _vm.IsCompactWindow && _vm.IsLibraryDrawerOpen)
            {
                e.Handled = LibraryViewHost.CloseInspector();
            }
            else if (Keyboard.FocusedElement is System.Windows.Controls.TextBox search &&
                     (_vm.ActiveSection switch
                     {
                         "Mods" => search == LibraryViewHost.SearchBox,
                         "Conflicts" => search == ConflictWorkspace.ConflictSearchInput,
                         "Profiles" => search == ShareWorkspace.ExportSearchBox || search == ShareWorkspace.ImportSearchBox,
                         _ => false,
                     }) &&
                     search.Text.Length > 0)
            {
                search.SetCurrentValue(System.Windows.Controls.TextBox.TextProperty, string.Empty);
                search.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
                e.Handled = true;
            }

            return;
        }

        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _vm.ToggleCommandPaletteCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.OemPlus or Key.Add)
        {
            _vm.IncreaseFontScaleCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.OemMinus or Key.Subtract)
        {
            _vm.DecreaseFontScaleCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.D0 or Key.NumPad0)
        {
            _vm.ResetFontScaleCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_vm.CanApplyDraftNow && _vm.ApplyDraftCommand.CanExecute(null))
            {
                _vm.ApplyDraftCommand.Execute(null);
            }
            else if (!e.IsRepeat)
            {
                _vm.ShowToast(_vm.HasPendingChanges ? _vm.ApplyDraftToolTip :
                    Loc.Pick("当前没有待应用的更改。", "There are no pending changes."), "info");
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var search = ResolveWorkspaceSearch();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_vm.IsAnyModalOpen || !search.IsVisible) return;
                search.BringIntoView();
                search.Focus();
                search.SelectAll();
            }));
            e.Handled = true;
            return;
        }

        // ListBox handles Space itself. Intercept only the row that actually owns the key,
        // leaving nested check boxes, text inputs and the rest of the workspace alone.
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None &&
            _vm.ActiveSection == "Mods" && e.OriginalSource is System.Windows.Controls.ListBoxItem row &&
            System.Windows.Controls.ItemsControl.ItemsControlFromItemContainer(row) == LibraryViewHost.ModListBox &&
            row.IsVisible && row.DataContext is ModItemViewModel mod)
        {
            e.Handled = true;
            if (!_vm.IsBusy && !e.IsRepeat)
            {
                _vm.SelectedMod = mod;
                mod.DraftEnabled = !mod.DraftEnabled;
            }
            return;
        }

        if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (_vm.RefreshAllCommand.CanExecute(null))
            {
                _vm.RefreshAllCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.F9 && Keyboard.Modifiers == ModifierKeys.None && Keyboard.FocusedElement is not WpfTextBoxBase)
        {
            if (!e.IsRepeat) RequestShellLaunch();

            e.Handled = true;
        }
    }
}
