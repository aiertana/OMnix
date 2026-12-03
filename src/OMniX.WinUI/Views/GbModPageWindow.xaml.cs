using OMniX.Core.GamesService.Interfaces;
using OMniX.WinUI.ViewModels.ModPageViewModels;
using System.IO;
using WinUIEx;

namespace OMniX.WinUI.Views;

/// <summary>
///     二开：GameBanana Mod 详情窗口（薄壳）。详情 UI 全部在 GbModDetailView，
///     商店页内嵌 overlay 与这个窗口共用同一份视图。
/// </summary>
public sealed partial class GbModPageWindow : WindowEx
{
    public GbModPageWindow(Uri gameBananaUri, IModdableObject moddableObject)
    {
        var cts = new CancellationTokenSource();
        var viewModel = new ModPageVM(gameBananaUri, moddableObject, this, cts.Token);
        InitializeComponent();
        Content = new GbModDetailView(viewModel);

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets/GameBananaIcon.ico"));

        Closed += (_, _) =>
        {
            cts.Cancel();
            cts.Dispose();
        };
    }
}