using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OMniX.WinUI.ViewModels.ModPageViewModels;

namespace OMniX.WinUI.Views;

/// <summary>
///     二开：GameBanana Mod 详情视图（内嵌版）。
///     以前点商店卡片弹独立 GbModPageWindow 窗口，参考 Timbre 改为商店页内
///     overlay 导航：这个 UserControl 由 GameBananaPage 挂进覆盖层，
///     CloseRequested 时宿主收起 overlay 并释放 VM 的取消令牌。
/// </summary>
public sealed partial class GbModDetailView : UserControl
{
    public ModPageVM ViewModel { get; }

    /// <summary>宿主（商店页）订阅：收起 overlay / 释放 CTS。</summary>
    public event Action? CloseRequested;

    public GbModDetailView(ModPageVM viewModel)
    {
        ViewModel = viewModel;
        ViewModel.CloseRequested += () => CloseRequested?.Invoke();
        InitializeComponent();
    }

    /// <summary>顶栏「←」返回商店。</summary>
    private void Back_Click(object sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke();

    /// <summary>底部「我已有此 Mod」：不装了，直接返回。</summary>
    private void HaveMod_Click(object sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke();

    /// <summary>主图区域滚轮：上滚上一张、下滚下一张；标记 Handled，别连带滚动外层页面。</summary>
    private void PreviewArea_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint((UIElement)sender).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        ViewModel.StepPreview(delta);
        e.Handled = true;
    }

    /// <summary>缩略条点击 → 换主图（字节下载 530 变体）。</summary>
    private void PreviewThumb_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PreviewThumbVm thumb)
        {
            ViewModel.SelectPreviewCommand.Execute(thumb.Url);
        }
    }

    /// <summary>右下角指示条点击 → 按序号切图。</summary>
    private void PreviewBar_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PreviewThumbVm thumb })
        {
            ViewModel.SelectPreviewCommand.Execute(thumb.Url);
        }
    }

    /// <summary>角色选择器搜索框（Flyout 内，普通 Binding 不吃 VM 命令，走事件）。</summary>
    private void TargetFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box)
        {
            ViewModel.TargetFilter = box.Text;
        }
    }

    /// <summary>角色选择器点选 → 选中并收起 Flyout。</summary>
    private void TargetList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is InstallTargetOption option)
        {
            ViewModel.SelectedInstallTargetOption = option;
            TargetPickerFlyout.Hide();
        }
    }
}
