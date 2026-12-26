using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace L4D2Mods.Desktop.Views.Conflicts;

public partial class ConflictsView : System.Windows.Controls.UserControl
{
    public ConflictsView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 混搭矩阵单元格不设 GroupName 且以 OneWay 绑定 IsWinner；
    /// 点击后立即强制回读绑定目标，确保若用户取消 ModelCaution 确认框或写入被拒，按钮视觉状态绝不残留错误选中态。
    /// </summary>
    private void OnMixCellClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton toggle)
        {
            BindingOperations.GetBindingExpression(toggle, ToggleButton.IsCheckedProperty)?.UpdateTarget();
        }
    }

    internal bool CyclePane() => Behaviors.WorkspaceNavigation.Cycle(WorkspaceScroll, SubjectsPane, MatrixPane);

    private void GoToMatrix(object sender, RoutedEventArgs e) =>
        Behaviors.WorkspaceNavigation.Jump(WorkspaceScroll, MatrixPane);
}
