using System.Text.Json;
using OMniX.Core.Contracts.Services;
using OMniX.Core.GamesService;
using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.GamesService.Models;
using OMniX.WinUI.Contracts.Services;
using OMniX.WinUI.Helpers;
using Serilog;

namespace OMniX.WinUI.Services.AppManagement;

/// <summary>
///     全局角色库。角色元数据来自每个游戏的 characters.json + 用户自建角色，
///     和「当前游戏有没有配 Mod 目录」完全无关；Mod 目录仍然归游戏配置管。
/// </summary>
public sealed class CharacterLibraryService
{
    public const string PendingGameFilterKey = "CharacterLibrary.PendingGameFilter";

    public sealed record FilterOption(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly GameDataRootService _dataRoot;
    private readonly ILocalSettingsService _localSettingsService;
    private readonly IGameService _gameService;
    private readonly ISkinManagerService _skinManagerService;
    private readonly SelectedGameService _selectedGameService;
    private readonly ILogger _logger = Log.ForContext<CharacterLibraryService>();

    private readonly List<ICharacter> _characters = [];
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public CharacterLibraryService(GameDataRootService dataRoot, ILocalSettingsService localSettingsService,
        IGameService gameService, ISkinManagerService skinManagerService, SelectedGameService selectedGameService)
    {
        _dataRoot = dataRoot;
        _localSettingsService = localSettingsService;
        _gameService = gameService;
        _skinManagerService = skinManagerService;
        _selectedGameService = selectedGameService;
    }

    public IReadOnlyList<ICharacter> AllCharacters => _characters;

    public IReadOnlyList<FilterOption> Filters { get; } =
        [new FilterOption(string.Empty, "全部"), .. GameCatalog.All.Select(g => new FilterOption(g.Id, g.FallbackName))];

    /// <summary>页面默认筛到当前配置的游戏；没有对应项就退回「全部」</summary>
    public async Task<FilterOption> GetCurrentGameFilterAsync()
    {
        var coreName = await _selectedGameService.GetSelectedGameAsync();
        var gameId = GameConfigSchemas.ToGameId(coreName);
        return Filters.FirstOrDefault(f => f.Id == gameId) ?? Filters[0];
    }

    public IReadOnlyList<ICharacter> GetByGame(string? gameId) =>
        string.IsNullOrWhiteSpace(gameId)
            ? _characters
            : _characters.Where(c => string.Equals(c.GameId, gameId, StringComparison.OrdinalIgnoreCase)).ToList();

    public async Task InitializeAsync()
    {
        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_initialized)
                return;

            // 角色 CRUD 仍走 GameService；这里顺手保证它可用（不需要 Mod 目录）
            if (!_gameService.IsInitialized)
            {
                var selected = await _selectedGameService.GetSelectedGameAsync();
                await _gameService.InitializeAsync(new InitializationOptions
                {
                    AssetsDirectory = GameAssetsLocator.Resolve(_dataRoot, selected),
                    LocalSettingsDirectory = _localSettingsService.ApplicationDataFolder,
                    GameId = GameConfigSchemas.ToGameId(selected)
                });
            }

            // 没配 Mod 目录的游戏也会进角色页。SkinManager 未初始化时它的 Mod 目录是 null，
            // 任何 GetCharacterModList 都会空引用。给它一个空的本地目录兜底，角色页就只显示 0 个 Mod，
            // 不会再把整页带崩。
            if (!_skinManagerService.IsInitialized)
            {
                var emptyMods = Path.Combine(_localSettingsService.ApplicationDataFolder, "EmptyMods");
                Directory.CreateDirectory(emptyMods);
                await _skinManagerService.InitializeAsync(emptyMods, null);
            }

            await ReloadAsync();
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task ReloadAsync()
    {
        var characters = new List<ICharacter>();

        foreach (var game in GameCatalog.All)
        {
            var gameCharacters = new List<ICharacter>();
            var assetsDirectory = ResolveAssetsDirectory(game.Id, game.AssetsFolder);
            var charactersFile = Path.Combine(assetsDirectory, "characters.json");
            if (!File.Exists(charactersFile))
                continue;

            var imageFolder = Path.Combine(assetsDirectory, "Images", "Characters");
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(charactersFile));
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var element in document.RootElement.EnumerateArray())
                {
                    try
                    {
                        gameCharacters.Add(Character.CreateFromLibraryJson(game.Id, element.GetRawText(), imageFolder));
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(ex, "角色库跳过 {Game} 的一条坏数据", game.Id);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "角色库读不到 {Game} 的角色数据", game.Id);
            }

            // 用户自建角色仍放在旧的分游戏设置目录里，合并进来才算完整角色库
            var coreName = GameConfigSchemas.ToCoreName(game.Id);
            var settingsFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OMniX", "ApplicationData_" + coreName + DebugSuffix);
            await GameService.ApplyCharacterOverridesToLibraryAsync(settingsFolder, gameCharacters);
            characters.AddRange(gameCharacters);
            characters.AddRange(await GameService.LoadCustomCharactersFromSettingsAsync(game.Id, settingsFolder));
        }

        _characters.Clear();
        _characters.AddRange(characters);
        _logger.Information("全局角色库加载完成：{Count} 个角色（{Games} 个游戏）", _characters.Count, GameCatalog.All.Count);
    }

    private string ResolveAssetsDirectory(string gameId, string assetsFolder)
    {
        var packagedById = Path.Combine(_dataRoot.GamesDataRoot, gameId);
        if (File.Exists(Path.Combine(packagedById, "game.json")))
            return packagedById;

        return GameAssetsLocator.Resolve(_dataRoot, assetsFolder);
    }

#if DEBUG
    private const string DebugSuffix = "_Debug";
#else
    private const string DebugSuffix = "";
#endif

    /// <summary>首页切换游戏时记一笔，角色页下次打开就自动筛到这个游戏</summary>
    public async Task SetPendingGameFilterAsync(string gameId)
    {
        await _localSettingsService.SaveSettingAsync(PendingGameFilterKey, gameId, SettingScope.App);
    }

    /// <summary>角色页读取并清掉这笔记录，避免以后每次打开都被锁在同一个游戏</summary>
    public async Task<string?> ConsumePendingGameFilterAsync()
    {
        var gameId = await _localSettingsService.ReadSettingAsync<string>(PendingGameFilterKey, SettingScope.App);
        if (!string.IsNullOrWhiteSpace(gameId))
            await _localSettingsService.SaveSettingAsync(PendingGameFilterKey, string.Empty, SettingScope.App);
        return gameId;
    }
}
