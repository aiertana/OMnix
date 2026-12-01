using Microsoft.UI.Xaml.Controls;
using OMniX.WinUI.ViewModels;
using Serilog;

namespace OMniX.WinUI.Views.Dialogs;

public sealed partial class UnfiledModOrganizerDialog : ContentDialog
{
    public UnfiledModOrganizerViewModel ViewModel { get; }

    public UnfiledModOrganizerDialog()
    {
        ViewModel = App.GetService<UnfiledModOrganizerViewModel>();
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            try
            {
                await ViewModel.InitializeAsync();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "整理未归档 Mod 弹窗初始化失败");
                ViewModel.Status = $"初始化失败：{ex.Message}";
            }
        };
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var deferral = args.GetDeferral();
        try
        {
            await ViewModel.MoveSelectedAsync();
        }
        finally
        {
            deferral.Complete();
        }
    }
}
