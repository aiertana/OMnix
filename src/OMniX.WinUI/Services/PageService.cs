using CommunityToolkit.Mvvm.ComponentModel;
using OMniX.WinUI.Contracts.Services;
using OMniX.WinUI.ViewModels;
using OMniX.WinUI.ViewModels.CharacterGalleryViewModels;
using OMniX.WinUI.ViewModels.CharacterManagerViewModels;
using OMniX.WinUI.ViewModels.SettingsViewModels;
using OMniX.WinUI.Views;
using OMniX.WinUI.Views.CharacterManager;
using OMniX.WinUI.Views.Settings;
using Microsoft.UI.Xaml.Controls;

namespace OMniX.WinUI.Services;

public class PageService : IPageService
{
    private readonly Dictionary<string, Type> _pages = new();

    public PageService()
    {
        Configure<StartupViewModel, StartupPage>();
        Configure<SettingsViewModel, SettingsPage>();
        Configure<NotificationsViewModel, NotificationsPage>();
        Configure<CharactersViewModel, CharactersPage>();
        Configure<ViewModels.CharacterDetailsViewModels.CharacterDetailsViewModel,
            Views.CharacterDetailsPages.CharacterDetailsPage>();
        Configure<DebugViewModel, DebugPage>();
        Configure<CharacterManagerViewModel, CharacterManagerPage>();
        Configure<EditCharacterViewModel, EditCharacterPage>();
        Configure<EasterEggVM, EasterEggPage>();
        Configure<ModsOverviewVM, ModsOverviewPage>();
        Configure<ModInstallerVM, ModInstallerPage>();
        // 二开：侧栏「GameBanana」（原 Mod 安装占位页改挂在线商店）
        Configure<GameBananaStoreVM, GameBananaPage>();
        Configure<PresetViewModel, PresetPage>();
        Configure<PresetDetailsViewModel, PresetDetailsPage>();
        Configure<ModSelectorViewModel, ModSelector>();
        Configure<CharacterGalleryViewModel, CharacterGalleryPage>();
        Configure<CommandsSettingsViewModel, CommandsSettingsPage>();
        Configure<CreateCharacterViewModel, CreateCharacterPage>();
        Configure<HomeViewModel, HomePage>();
        Configure<FeatureAreaViewModel, FeatureAreaPage>();
        Configure<AboutViewModel, AboutPage>();
    }

    public Type GetPageType(string key)
    {
        Type? pageType;
        lock (_pages)
        {
            if (!_pages.TryGetValue(key, out pageType))
            {
                throw new ArgumentException($"Page not found: {key}. Did you forget to call PageService.Configure?");
            }
        }

        return pageType;
    }

    private void Configure<VM, V>()
        where VM : ObservableObject
        where V : Page
    {
        lock (_pages)
        {
            var key = typeof(VM).FullName!;
            if (_pages.ContainsKey(key))
            {
                throw new ArgumentException($"The key {key} is already configured in PageService");
            }

            var type = typeof(V);
            if (_pages.ContainsValue(type))
            {
                throw new ArgumentException(
                    $"This type is already configured with key {_pages.First(p => p.Value == type).Key}");
            }

            _pages.Add(key, type);
        }
    }
}