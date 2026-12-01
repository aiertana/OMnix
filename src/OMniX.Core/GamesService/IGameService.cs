using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.GamesService.Models;
using OMniX.Core.GamesService.Requests;

namespace OMniX.Core.GamesService;

public interface IGameService
{
    public GameInfo GameInfo { get; }
    /// <summary>角色元数据是否已完成初始化。没配置 Mod 目录时角色库仍然可以用。</summary>
    public bool IsInitialized { get; }
    public string GameName { get; }
    public string GameShortName { get; }
    public string GameIcon { get; }

    public string GameServiceSettingsFilePath { get; }
    public Uri GameBananaUrl { get; }

    public event EventHandler? Initialized;

    public Task<ICollection<InternalName>> PreInitializedReadModObjectsAsync(string assetsDirectory);

    public Task InitializeAsync(string assetsDirectory, string localSettingsDirectory);

    public Task InitializeAsync(string assetsDirectory, string localSettingsDirectory, string? gameId);

    public Task InitializeAsync(InitializationOptions options);

    public Task SetCharacterOverrideAsync(ICharacter character, OverrideCharacterRequest request);

    public Task DisableCharacterAsync(ICharacter character);

    public Task EnableCharacterAsync(ICharacter character);
    public Task ResetOverrideForCharacterAsync(ICharacter character);


    public Task<ICharacter> CreateCharacterAsync(CreateCharacterRequest characterRequest);

    /// <summary>二开：新建角色直接写进游戏资源包的 characters.json，图片也存进 Images\Characters</summary>
    public Task<ICharacter> CreateCharacterInAssetsAsync(CreateCharacterRequest characterRequest, string assetsDirectory);

    /// <summary>
    ///     二开：为识别不到的 Mod 文件夹创建（或复用）一个占位角色
    /// </summary>
    public Task<ICharacter?> GetOrCreatePlaceholderCharacterAsync(string folderName);

    public Task<(string json, ICharacter character)> CreateJsonCharacterExportAsync(CreateCharacterRequest characterRequest);


    public Task<ICharacter> EditCustomCharacterAsync(InternalName internalName, EditCustomCharacterRequest characterRequest);

    public Task<ICharacter> DeleteCustomCharacterAsync(InternalName internalName);


    public ICharacter? QueryCharacter(string keywords,
        IEnumerable<ICharacter>? restrictToCharacters = null, int minScore = 100);

    public ICharacter? GetCharacterByIdentifier(string internalName, bool includeDisabledCharacters = false);


    public Dictionary<ICharacter, int> QueryCharacters(string searchQuery,
        IEnumerable<ICharacter>? restrictToCharacters = null, int minScore = 100,
        bool includeDisabledCharacters = false);

    public Dictionary<IModdableObject, int> QueryModdableObjects(string searchQuery,
        ICategory? category = null, int minScore = 100);

    public List<IGameElement> GetElements();

    public List<IGameClass> GetClasses();

    public List<IRegion> GetRegions();

    public List<ICharacter> GetCharacters(bool includeDisabled = false);
    public List<ICharacter> GetDisabledCharacters();

    public List<ICategory> GetCategories();
    public List<IModdableObject> GetModdableObjects(ICategory category, GetOnly getOnlyStatus = GetOnly.Enabled);
    public List<IModdableObject> GetAllModdableObjects(GetOnly getOnlyStatus = GetOnly.Enabled);

    public List<T> GetAllModdableObjectsAsCategory<T>(GetOnly getOnlyStatus = GetOnly.Enabled)
        where T : IModdableObject;

    public IModdableObject? GetModdableObjectByIdentifier(InternalName? internalName,
        GetOnly getOnlyStatus = GetOnly.Enabled);

    public bool IsMultiMod(IModdableObject moddableObject);
    public string OtherCharacterInternalName { get; }
    public string GlidersCharacterInternalName { get; }
    public string WeaponsCharacterInternalName { get; }
}

public class InitializationOptions
{
    public required string AssetsDirectory { get; set; }
    public required string LocalSettingsDirectory { get; set; }

    /// <summary>角色归属游戏 Id（GameCatalog Id）。老调用方不传时留空。</summary>
    public string GameId { get; set; } = string.Empty;
    public ICollection<string>? DisabledCharacters { get; set; }

    /// <summary>
    ///     皮肤是否拆成独立角色条目。默认关闭 —— 保持角色详情页里那套皮肤切换器的设计：
    ///     皮肤挂在角色身上（Character.Skins），点切换器换皮肤、右侧 Mod 列表跟着换。
    ///     打开的话皮肤会被 ClearAndReturnSkins 摘走变成独立角色，Skins 只剩默认皮肤，
    ///     切换器就废了（按钮变灰、列表永远不按皮肤过滤）。
    /// </summary>
    public bool CharacterSkinsAsCharacters { get; set; }
}

/// <summary>
/// Some ModdableObjects can be disabled by the user, this enum allows to filter them
/// </summary>
public enum GetOnly
{
    Enabled,
    Disabled,
    Both
}

// Genshin => weapon
// Honkai => Path
public interface IGameClass : IImageSupport, INameable, IEquatable<IGameClass>
{
}

// Genshin => Element
// Honkai => Element
public interface IGameElement : IImageSupport, INameable, IEquatable<IGameElement>
{
}

// Genshin => Mondstadt
// Honkai => Belobog
public interface IRegion : INameable
{
}

public interface IRarity
{
    public int Rarity { get; }
}

/// <summary>
/// Has image support
/// </summary>
public interface IImageSupport
{
    /// <summary>
    /// This is null if no image is available
    /// </summary>
    public Uri? ImageUri { get; internal set; }
}

public interface IDateSupport
{
    public DateTime? ReleaseDate { get; internal set; }
}

public interface IUi : IModdableObject
{
}

public interface IGliders : IModdableObject
{
}

public interface IWeapon : IModdableObject, IRarity
{
    public IGameClass GameClass { get; }
}

public interface ICategory : INameable, IEquatable<ICategory>
{
    public string DisplayNamePlural { get; internal set; }
    ModCategory ModCategory { get; init; }
    public Type ModdableObjectType { get; }
}

public enum ModCategory
{
    Character,
    NPC,
    Object,
    Ui,
    Gliders,
    Weapons,
    Custom
}