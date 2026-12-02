// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

using OMniX.Core.GamesService.Interfaces;
using OMniX.WinUI.Contracts.Services;
using OMniX.WinUI.ViewModels.ModPageViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.IO;

namespace OMniX.WinUI.Views;

public sealed partial class GbModPageWindow : WindowEx
{
    public readonly ModPageVM ViewModel;
    public readonly IThemeSelectorService ThemeSelectorService = App.GetService<IThemeSelectorService>();

    private CancellationTokenSource? _cts;

    public GbModPageWindow(Uri gameBananaUri, IModdableObject moddableObject)
    {
        _cts = new CancellationTokenSource();

        ViewModel = new ModPageVM(gameBananaUri, moddableObject, this, _cts.Token);
        InitializeComponent();

        // OMniX 娘圆角图标，商店与下载窗口共用
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets/GameBananaIcon.ico"));

        // 二开：不再用 ThemeSelectorService 覆盖主题 —— 之前这里会把 XAML 里的
        // RequestedTheme="Light" 冲掉，系统/应用开深色时整窗发黑（用户明确要浅色）。
        // 主题一律以 XAML 的 Page.RequestedTheme="Light" 为准。

        Closed += (_, _) =>
        {
            if (_cts is null) return;
            var cts = _cts;
            _cts = null;
            cts?.Cancel();
            cts?.Dispose();
        };
    }

    /// <summary>缩略条点击 → 换主图（数据在 ModPageVM，字节下载解码）。</summary>
    private void PreviewThumb_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PreviewThumbVm thumb)
        {
            ViewModel.SelectPreviewCommand.Execute(thumb.Url);
        }
    }
}