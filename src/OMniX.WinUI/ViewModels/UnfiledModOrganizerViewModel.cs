using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.Services;
using OMniX.WinUI.Services.AppManagement;
using Serilog;

namespace OMniX.WinUI.ViewModels;

/// <summary>Timbre Health 页那套「未归档 Mod → 选角色 → 批量归档」的 VM。</summary>
public partial class UnfiledModOrganizerViewModel : ObservableRecipient
{
    private readonly UnfiledModOrganizerService _organizer;
    private readonly CharacterLibraryService _characterLibrary;
    private readonly ILogger _logger = Log.ForContext<UnfiledModOrganizerViewModel>();

    public UnfiledModOrganizerViewModel(UnfiledModOrganizerService organizer,
        CharacterLibraryService characterLibrary)
    {
        _organizer = organizer;
        _characterLibrary = characterLibrary;
    }

    public ObservableCollection<UnfiledModOrganizerService.UnfiledModItem> Items { get; } = [];
    public ObservableCollection<ICharacter> Characters { get; } = [];

    [ObservableProperty] private ICharacter? _selectedCharacter;
    [ObservableProperty] private string _status = "点「扫描」列出散落在 Mods 根目录、还没归到任何角色的文件夹。";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasItems;

    public int SelectedCount => Items.Count(x => x.IsSelected);

    public async Task InitializeAsync()
    {
        if (Characters.Count > 0)
            return;

        await _characterLibrary.InitializeAsync();
        foreach (var character in _characterLibrary.AllCharacters
                     .OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
            Characters.Add(character);

        var currentFilter = await _characterLibrary.GetCurrentGameFilterAsync();
        SelectedCharacter = !string.IsNullOrWhiteSpace(currentFilter.Id)
            ? Characters.FirstOrDefault(x => x.GameId == currentFilter.Id)
            : null;
        Scan();
    }

    [RelayCommand]
    private void Scan()
    {
        Items.Clear();
        try
        {
            foreach (var item in _organizer.Scan())
                Items.Add(item);

            HasItems = Items.Count > 0;
            Status = Items.Count == 0
                ? "没找到未归档的 Mod 文件夹。"
                : $"找到 {Items.Count} 个未归档文件夹，勾选后选择目标角色即可批量归档。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "扫描未归档 Mod 失败");
            Status = $"扫描失败：{ex.Message}";
        }
    }

    [RelayCommand]
    public async Task MoveSelectedAsync()
    {
        if (SelectedCharacter is null)
        {
            Status = "请先选择目标角色。";
            return;
        }

        var selected = Items.Where(x => x.IsSelected).Select(x => x.Id).ToList();
        if (selected.Count == 0)
        {
            Status = "请先勾选要归档的文件夹。";
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _organizer.MoveAsync(selected, SelectedCharacter.InternalName.ToString());
            foreach (var item in result.MovedCount > 0
                         ? Items.Where(x => selected.Contains(x.Id, StringComparer.OrdinalIgnoreCase)).ToList()
                         : [])
                Items.Remove(item);

            HasItems = Items.Count > 0;
            var suffix = result.Errors.Count == 0 ? string.Empty : $"；{result.Errors.Count} 项失败：{string.Join("；", result.Errors.Take(3))}";
            Status = $"已把 {result.MovedCount} 个文件夹归档到「{SelectedCharacter.DisplayName}」{suffix}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "归档 Mod 失败");
            Status = $"归档失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
