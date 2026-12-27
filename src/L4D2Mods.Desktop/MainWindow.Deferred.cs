namespace L4D2Mods.Desktop;

public partial class MainWindow
{
    internal Views.Library.LibraryView LibraryViewHost => (Views.Library.LibraryView)LibraryViewHostSlot.EnsureView();
    internal Views.Conflicts.ConflictsView ConflictWorkspace => (Views.Conflicts.ConflictsView)ConflictWorkspaceSlot.EnsureView();
    internal Views.Share.ShareView ShareWorkspace => (Views.Share.ShareView)ShareWorkspaceSlot.EnsureView();
    internal Views.Diagnostics.DiagnosticsView SettingsWorkspace => (Views.Diagnostics.DiagnosticsView)SettingsWorkspaceSlot.EnsureView();
    internal Views.Shell.ModalHost ModalHostView => (Views.Shell.ModalHost)ModalHostViewSlot.EnsureView();
}
