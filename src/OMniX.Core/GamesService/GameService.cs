using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using FuzzySharp;
using OMniX.Core.Contracts.Services;
using OMniX.Core.GamesService.Exceptions;
using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.GamesService.JsonModels;
using OMniX.Core.GamesService.Models;
using OMniX.Core.GamesService.Requests;
using OMniX.Core.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Serilog;
using JsonElement = OMniX.Core.GamesService.JsonModels.JsonElement;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace OMniX.Core.GamesService;

public class GameService : IGameService
{
    private readonly ILogger _logger;
    private readonly ILanguageLocalizer _localizer;

    private InitializationOptions _options = null!;
    private DirectoryInfo _assetsDirectory = null!;
    private DirectoryInfo? _languageOverrideDirectory;

    private GameSettingsManager _gameSettingsManager = null!;


    public GameInfo GameInfo { get; private set; } = null!;
    public string GameName => GameInfo.GameName;
    public string GameShortName => GameInfo.GameShortName;
    public string GameIcon => GameInfo.GameIcon;
    public string GameServiceSettingsFilePath => _gameSettingsManager.SettingsFilePath;
    public Uri GameBananaUrl => GameInfo.GameBananaUrl;
    public event EventHandler? Initialized;

    private readonly EnableableList<ICharacter> _characters = new();

    private readonly EnableableList<INpc> _npcs = new();
    private readonly EnableableList<IGameObject> _gameObjects = new();
    private readonly EnableableList<IWeapon> _weapons = new();

    private readonly List<IModdableObject> _duplicateInternalNames = new();

    private readonly List<ICategory> _categories = new();

    private Elements Elements { get; set; } = null!;

    private Classes Classes { get; set; } = null!;

    private Regions Regions { get; set; } = null!;

    private readonly JsonSerializerOptions _jsonSerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    public GameService(ILogger logger, ILanguageLocalizer localizer)
    {
        _logger = logger;
        _localizer = localizer;
        _localizer.LanguageChanged += LanguageChangedHandler;
    }

    private bool _initialized;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    public bool IsInitialized => _initialized;

    public Task InitializeAsync(string assetsDirectory, string localSettingsDirectory) =>
        InitializeAsync(assetsDirectory, localSettingsDirectory, null);

    public Task InitializeAsync(string assetsDirectory, string localSettingsDirectory, string? gameId)
    {
        var options = new InitializationOptions
        {
            AssetsDirectory = assetsDirectory,
            LocalSettingsDirectory = localSettingsDirectory,
            GameId = gameId ?? string.Empty
        };

        return InitializeAsync(options);
    }


    public async Task InitializeAsync(InitializationOptions options)
    {
        // 外壳有两处会初始化（启动处理器 + ShellPage 兜底），并发跑会把角色加两遍，
        // 然后被 CheckIfDuplicateInternalNameExists 拦下来，表现为切游戏后卡死。
        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ArgumentNullException.ThrowIfNull(options, nameof(options));

            if (_initialized)
            {
                // 同一款游戏的重复调用直接当成功；不同游戏才报错（切游戏要重启进程）
                if (string.Equals(_options.GameId, options.GameId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(_options.AssetsDirectory, options.AssetsDirectory, StringComparison.OrdinalIgnoreCase))
                    return;

                throw new InvalidOperationException("GameService is already initialized");
            }

            _options = options;

            _assetsDirectory = new DirectoryInfo(options.AssetsDirectory);
            if (!_assetsDirectory.Exists)
                throw new DirectoryNotFoundException($"Directory not found at path: {_assetsDirectory.FullName}");

            var settingsDirectory = new DirectoryInfo(options.LocalSettingsDirectory);
            settingsDirectory.Create();

            _gameSettingsManager = new GameSettingsManager(_logger, settingsDirectory);

            await InitializeGameInfoAsync().ConfigureAwait(false);

            await InitializeRegionsAsync().ConfigureAwait(false);

            await InitializeElementsAsync().ConfigureAwait(false);

            await InitializeClassesAsync().ConfigureAwait(false);

            await InitializeCharactersAsync().ConfigureAwait(false);

            await InitializeNpcsAsync().ConfigureAwait(false);

            await InitializeObjectsAsync().ConfigureAwait(false);

            await InitializeWeaponsAsync().ConfigureAwait(false);

            await MapCategoriesLanguageOverrideAsync().ConfigureAwait(false);

            await InitializeCustomCharactersAsync().ConfigureAwait(false);

            // 角色库全局化：每个角色都带上归属游戏，哪怕该游戏还没配 Mod 目录
            if (!string.IsNullOrWhiteSpace(_options.GameId))
            {
                foreach (var character in _characters)
                    character.ModdableObject.GameId = _options.GameId;
            }

            CheckIfDuplicateInternalNameExists();

            _initialized = true;
            Initialized?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _initLock.Release();
        }
    }


    /// <summary>
    ///     游戏资源包的根目录（GamesData）。外壳启动时把它指过去；
    ///     为空就只用程序内置的那份。管理功能始终在 Core，这里指的只是资源。
    /// </summary>
    public static string? ExternalAssetsRoot { get; set; }

    /// <summary>先找 GamesData 里的包，没有再回退程序内置那份。</summary>
    private static string ResolveGameAssetDirectory(SupportedGames game)
    {
        if (!string.IsNullOrWhiteSpace(ExternalAssetsRoot))
        {
            var packaged = Path.Combine(ExternalAssetsRoot, game.ToString());

            if (File.Exists(Path.Combine(packaged, "game.json")))
                return packaged;
        }

        return Path.Combine(AppContext.BaseDirectory, "Assets", "Games", game.ToString());
    }

    public static async Task<GameInfo?> GetGameInfoAsync(SupportedGames game)
    {
        var gameAssetDir = ResolveGameAssetDirectory(game);

        var gameFilePath = Path.Combine(gameAssetDir, "game.json");

        if (!File.Exists(gameFilePath))
            return null;

        var jsonGameInfo =
            JsonSerializer.Deserialize<JsonGame>(await File.ReadAllTextAsync(gameFilePath).ConfigureAwait(false));

        if (jsonGameInfo is null)
            throw new InvalidOperationException($"{gameFilePath} file is empty");

        return new GameInfo(jsonGameInfo, new DirectoryInfo(gameAssetDir));
    }

    /// <summary>
    ///     从旧的分游戏设置目录里读出用户自建角色，供全局角色库合并显示。
    ///     这里是只读，不碰当前单例的状态。
    /// </summary>
    public static async Task<IReadOnlyList<ICharacter>> LoadCustomCharactersFromSettingsAsync(
        string gameId, string settingsDirectory)
    {
        var settingsFile = Path.Combine(settingsDirectory, "GameService.json");
        if (!File.Exists(settingsFile))
            return Array.Empty<ICharacter>();

        JObject root;
        try
        {
            root = JObject.Parse(await File.ReadAllTextAsync(settingsFile).ConfigureAwait(false));
        }
        catch (Exception)
        {
            return Array.Empty<ICharacter>();
        }

        // 老档案里这个键大小写不固定（character / Character），别用区分大小写的索引器
        var objects = root["CustomModObjects"] as JObject;
        var characterSection = objects?.Properties()
            .FirstOrDefault(p => string.Equals(p.Name, "Character", StringComparison.OrdinalIgnoreCase))
            ?.Value as JObject;
        if (characterSection is null)
            return Array.Empty<ICharacter>();

        var imageFolder = Path.Combine(settingsDirectory, "CustomImages", "CustomModdableObjects");
        var result = new List<ICharacter>();

        foreach (var property in characterSection.Properties())
        {
            var json = property.Value.ToObject<JsonCustomCharacter>();
            if (json is null || string.IsNullOrWhiteSpace(property.Name))
                continue;

            try
            {
                var character = Character.FromJson(property.Name, json)
                    .SetRegion(Array.Empty<IRegion>())
                    .SetClass(Array.Empty<IGameClass>())
                    .SetElement(Array.Empty<IGameElement>())
                    .CreateCharacter(imageFolder: imageFolder);
                character.GameId = gameId;
                result.Add(character);
            }
            catch (Exception)
            {
                // 单个坏档案不该让整个角色库打不开
            }
        }

        return result;
    }

    /// <summary>把用户导入的头像覆盖应用到全局角色库（和游戏配置无关，头像跟着角色走）</summary>
    public static async Task ApplyCharacterOverridesToLibraryAsync(string settingsDirectory,
        IEnumerable<ICharacter> characters)
    {
        var settingsFile = Path.Combine(settingsDirectory, "GameService.json");
        if (!File.Exists(settingsFile))
            return;

        JObject root;
        try
        {
            root = JObject.Parse(await File.ReadAllTextAsync(settingsFile).ConfigureAwait(false));
        }
        catch (Exception)
        {
            return;
        }

        if (root["CharacterOverrides"] is not JObject overrides)
            return;

        foreach (var character in characters.OfType<Character>())
        {
            var imageProperty = overrides.Properties().FirstOrDefault(p =>
                string.Equals(p.Name, character.InternalName.Id, StringComparison.OrdinalIgnoreCase));
            var image = imageProperty?.Value?["Image"]?.ToString();
            if (string.IsNullOrWhiteSpace(image) || !File.Exists(image))
                continue;

            character.ImageUri = new Uri(image);
        }
    }

    /// <summary>
    ///     二开：新建角色直接写进游戏资源包的 characters.json，头像也存到 Images\Characters，
    ///     不再往 C:\Users\...\ApplicationData_* 里塞自定义角色。
    /// </summary>
    public async Task<ICharacter> CreateCharacterInAssetsAsync(CreateCharacterRequest request,
        string assetsDirectory)
    {
        if (request.InternalName?.Id is null || request.InternalName.Id.IsNullOrEmpty())
            throw new InvalidModdableObjectException("InternalName must not be null or empty");

        if (GetAllModdableObjects(GetOnly.Both).Any(m => m.InternalNameEquals(request.InternalName)))
            throw new InvalidModdableObjectException(
                "A moddable object with the same internal name already exists. InternalName must be unique");

        var imageFolder = Path.Combine(assetsDirectory, "Images", "Characters");
        Directory.CreateDirectory(imageFolder);

        string? imageFileName = null;
        if (request.Image is not null)
        {
            if (!request.Image.IsFile || !File.Exists(request.Image.LocalPath))
                throw new InvalidModdableObjectException("Image must be a valid existing filesystem file");

            var extension = Path.GetExtension(request.Image.LocalPath);
            if (string.IsNullOrWhiteSpace(extension) ||
                !Constants.SupportedImageExtensions.Any(x =>
                    string.Equals(x, extension, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidModdableObjectException(
                    "Image must have a supported extension: " + string.Join(", ", Constants.SupportedImageExtensions));

            imageFileName = $"{request.InternalName.Id}{extension}";
            File.Copy(request.Image.LocalPath, Path.Combine(imageFolder, imageFileName), true);
        }

        var character = Character
            .FromJson(request.InternalName, new JsonCustomCharacter
            {
                DisplayName = request.DisplayName,
                Keys = request.Keys?.ToArray(),
                Class = request.Class,
                Element = request.Element,
                Image = imageFileName,
                IsMultiMod = request.IsMultiMod,
                Region = request.Region?.ToArray(),
                ModFilesName = request.ModFilesName,
                Rarity = request.Rarity,
                ReleaseDate = request.ReleaseDate?.ToString("O")
            })
            .SetRegion(Regions.AllRegions)
            .SetElement(Elements.AllElements)
            .SetClass(Classes.AllClasses)
            .CreateCharacter();

        if (imageFileName is not null)
            character.ImageUri = new Uri(Path.Combine(imageFolder, imageFileName));

        var charactersFile = Path.Combine(assetsDirectory, "characters.json");
        JArray array;
        try
        {
            array = File.Exists(charactersFile)
                ? JArray.Parse(await File.ReadAllTextAsync(charactersFile).ConfigureAwait(false))
                : [];
        }
        catch (Exception e)
        {
            throw new InvalidModdableObjectException($"Failed to read characters.json: {e.Message}", e);
        }

        array.Add(new JObject
        {
            ["Keys"] = new JArray(character.Keys.Select(k => (JToken)k.ToString())),
            ["ReleaseDate"] = character.ReleaseDate?.ToString("O"),
            ["Image"] = imageFileName,
            ["Rarity"] = character.Rarity,
            ["Element"] = character.Element.InternalName.ToString(),
            ["Class"] = character.Class.InternalName.ToString(),
            ["Region"] = new JArray(character.Regions.Select(r => (JToken)r.InternalName.ToString())),
            ["ModFilesName"] = character.ModFilesName,
            ["InGameSkins"] = new JArray(),
            ["InternalName"] = character.InternalName.ToString(),
            ["DisplayName"] = character.DisplayName
        });

        await File.WriteAllTextAsync(charactersFile, array.ToString(Formatting.Indented)).ConfigureAwait(false);

        character.DefaultCharacter = character.Clone();
        if (!string.IsNullOrWhiteSpace(_options.GameId))
            character.GameId = _options.GameId;
        _characters.Add(character);
        return character;
    }

    public async Task<ICollection<InternalName>> PreInitializedReadModObjectsAsync(string assetsDirectory)
    {
        if (_initialized)
        {
            _logger.Warning("GameService is already initialized");
            return GetAllModdableObjects(GetOnly.Both).Select(x => x.InternalName).ToList();
        }

        _assetsDirectory = new DirectoryInfo(assetsDirectory);
        if (!_assetsDirectory.Exists)
            throw new DirectoryNotFoundException($"Directory not found at path: {_assetsDirectory.FullName}");

        var modDirectories = new List<InternalName>();

        foreach (var predefinedCategory in Category.GetAllPredefinedCategories())
        {
            var jsonFilePath = Path.Combine(_assetsDirectory.FullName, predefinedCategory.InternalName.Id + ".json");
            if (!File.Exists(jsonFilePath))
                continue;
            try
            {
                var json = await File.ReadAllTextAsync(jsonFilePath).ConfigureAwait(false);
                var jsonBaseNameables = JsonSerializer.Deserialize<IEnumerable<JsonBaseNameable>>(json,
                    _jsonSerializerOptions);

                jsonBaseNameables ??= Array.Empty<JsonBaseNameable>();

                foreach (var jsonBaseNameable in jsonBaseNameables)
                {
                    if (jsonBaseNameable.InternalName.IsNullOrEmpty())
                        continue;

                    var internalName = new InternalName(jsonBaseNameable.InternalName);
                    if (modDirectories.Contains(internalName))
                        continue;
                    modDirectories.Add(internalName);
                }
            }
            catch (Exception)
            {
                _logger.Warning("Error while reading {JsonFile} during PreInitializedReadModObjectsAsync",
                    jsonFilePath);
            }
        }

        return modDirectories;
    }

    // TODO: Not happy with this, should consider reworking custom characters and overrides
    public async Task SetCharacterOverrideAsync(ICharacter character, OverrideCharacterRequest request)
    {
        if (character.IsCustomModObject)
            throw new InvalidOperationException($"Use {nameof(EditCustomCharacterAsync)} to modify a custom character");

        if (!request.AnyValuesSet)
            throw new ArgumentException("No values were set for editing character");

        await _gameSettingsManager.SetCharacterOverrideAsync(character.InternalName, (@override) =>
        {
            if (request.DisplayName.IsSet)
                @override.DisplayName = request.DisplayName;

            if (request.IsMultiMod.IsSet)
                @override.IsMultiMod = request.IsMultiMod;

            if (request.Keys.IsSet)
                @override.Keys = request.Keys;

            // 二开：所属属性。空字符串 = 「其他」（无属性）
            if (request.Element.IsSet)
                @override.Element = request.Element.ValueToSet;
        }).ConfigureAwait(false);

        if (request.DisplayName.IsSet)
            character.DisplayName = request.DisplayName.ValueToSet;

        if (request.IsMultiMod.IsSet)
            character.IsMultiMod = request.IsMultiMod.ValueToSet;

        if (request.Keys.IsSet)
            character.Keys = request.Keys.ValueToSet;

        if (request.Element.IsSet && character is Character overriddenCharacter)
            overriddenCharacter.Element = ResolveElementByName(request.Element.ValueToSet);


        if (request.Image.IsSet)
        {
            var image = await _gameSettingsManager.SetCharacterImageOverrideAsync(character.InternalName, request.Image).ConfigureAwait(false);
            if (image != null)
                character.ImageUri = image;
            else
            {
                if (File.Exists(character.DefaultCharacter.ImageUri?.LocalPath))
                    character.ImageUri = character.DefaultCharacter.ImageUri;
            }
        }
    }

    public async Task DisableCharacterAsync(ICharacter character)
    {
        if (character.IsCustomModObject)
            throw new InvalidOperationException($"Use {nameof(EditCustomCharacterAsync)} to modify a custom character");

        await _gameSettingsManager.SetIsDisabledOverride(character.InternalName, true).ConfigureAwait(false);
        var internalCharacter =
            _characters.FirstOrDefault(x => x.ModdableObject.InternalName == character.InternalName);

        if (internalCharacter is not null)
            internalCharacter.IsEnabled = false;
        else
            throw new InvalidOperationException($"Character with internal name {character?.InternalName} not found");
    }

    public async Task EnableCharacterAsync(ICharacter character)
    {
        if (character.IsCustomModObject)
            throw new InvalidOperationException($"Use {nameof(EditCustomCharacterAsync)} to modify a custom character");

        await _gameSettingsManager.SetIsDisabledOverride(character.InternalName, false).ConfigureAwait(false);
        var internalCharacter =
            _characters.FirstOrDefault(x => x.ModdableObject.InternalName == character.InternalName);

        if (internalCharacter is not null)
            internalCharacter.IsEnabled = true;
        else
            throw new InvalidOperationException($"Character with internal name {character?.InternalName} not found");
    }

    public async Task ResetOverrideForCharacterAsync(ICharacter character)
    {
        if (character.IsCustomModObject)
            throw new InvalidOperationException($"Use {nameof(EditCustomCharacterAsync)} to modify a custom character");

        await _gameSettingsManager.RemoveOverride(character.InternalName).ConfigureAwait(false);
        character.DisplayName = character.DefaultCharacter.DisplayName;
        character.ImageUri = character.DefaultCharacter.ImageUri;
        character.Keys = character.DefaultCharacter.Keys;
        character.IsMultiMod = character.DefaultCharacter.IsMultiMod;
    }

    public List<IModdableObject> GetModdableObjects(ICategory category, GetOnly getOnlyStatus = GetOnly.Enabled)
    {
        // 二开：「大世界」合并分类 —— 物件和武器一起显示，卡片各自的 ModCategory 不变，
        // 所以归档目录还是按各自分类走（大世界 / 武器）。
        if (category.InternalName.Id.Equals("OpenWorld", StringComparison.OrdinalIgnoreCase))
        {
            var merged = new List<IModdableObject>();
            merged.AddRange(_gameObjects.GetOfType(getOnlyStatus));
            merged.AddRange(_weapons.GetOfType(getOnlyStatus));
            return merged;
        }

        if (category.ModCategory == ModCategory.Character)
            return _characters.GetOfType(getOnlyStatus).Cast<IModdableObject>().ToList();

        if (category.ModCategory == ModCategory.NPC)
            return _npcs.GetOfType(getOnlyStatus).Cast<IModdableObject>().ToList();

        if (category.ModCategory == ModCategory.Object)
            return _gameObjects.GetOfType(getOnlyStatus).Cast<IModdableObject>().ToList();

        if (category.ModCategory == ModCategory.Weapons)
            return _weapons.GetOfType(getOnlyStatus).Cast<IModdableObject>().ToList();

        throw new ArgumentException($"Category {category.InternalName} is not supported");
    }


    public List<IModdableObject> GetAllModdableObjects(GetOnly getOnlyStatus = GetOnly.Enabled)
    {
        var moddableObjects = new List<IModdableObject>();

        moddableObjects.AddRange(_characters.GetOfType(getOnlyStatus));
        moddableObjects.AddRange(_npcs.GetOfType(getOnlyStatus));
        moddableObjects.AddRange(_gameObjects.GetOfType(getOnlyStatus));
        moddableObjects.AddRange(_weapons.GetOfType(getOnlyStatus));

        return moddableObjects;
    }

    public List<T> GetAllModdableObjectsAsCategory<T>(GetOnly getOnlyStatus = GetOnly.Enabled) where T : IModdableObject
    {
        if (typeof(T) == typeof(ICharacter))
            return _characters.GetOfType(getOnlyStatus).Cast<T>().ToList();

        if (typeof(T) == typeof(INpc))
            return _npcs.GetOfType(getOnlyStatus).Cast<T>().ToList();

        if (typeof(T) == typeof(IGameObject))
            return _gameObjects.GetOfType(getOnlyStatus).Cast<T>().ToList();

        if (typeof(T) == typeof(IWeapon))
            return _weapons.GetOfType(getOnlyStatus).Cast<T>().ToList();


        throw new ArgumentException($"Type {typeof(T)} is not supported");
    }

    // TODO: Not happy with this, should consider reworking custom characters and overrides
    public async Task<ICharacter> CreateCharacterAsync(CreateCharacterRequest characterRequest)
    {
        if (characterRequest.InternalName?.Id == null || characterRequest.InternalName.Id.IsNullOrEmpty())
            throw new InvalidModdableObjectException("InternalName must not be null or empty");

        if (GetAllModdableObjects(GetOnly.Both).Any(m => m.InternalNameEquals(characterRequest.InternalName)))
            throw new InvalidModdableObjectException("A moddable object with the same internal name already exists. InternalName must be unique");


        var internalCreateRequest = new JsonCustomCharacter()
        {
            DisplayName = characterRequest.DisplayName,
            Keys = characterRequest.Keys?.ToArray(),
            Class = characterRequest.Class,
            Element = characterRequest.Element,
            Image = characterRequest.Image?.LocalPath,
            IsMultiMod = characterRequest.IsMultiMod,
            Region = characterRequest.Region?.ToArray(),
            ModFilesName = characterRequest.ModFilesName,
            Rarity = characterRequest.Rarity,
            ReleaseDate = characterRequest.ReleaseDate?.ToString("O")
        };

        FileInfo? sourceImage = null;
        if (characterRequest.Image is not null)
        {
            if (!characterRequest.Image.IsFile || !File.Exists(characterRequest.Image.LocalPath))
                throw new InvalidModdableObjectException("Image must be a valid existing filesystem file");

            var imageExtension = Path.GetExtension(characterRequest.Image.LocalPath);

            if (imageExtension.IsNullOrEmpty())
                throw new InvalidModdableObjectException("Image must have an extension");

            if (Constants.SupportedImageExtensions.All(x => x != imageExtension))
                throw new InvalidModdableObjectException("Image must have a supported extension. Supported extensions are: " +
                                                         string.Join(", ", Constants.SupportedImageExtensions));

            sourceImage = new FileInfo(characterRequest.Image.LocalPath);
        }


        Character character;
        try
        {
            character = Character
                .FromJson(characterRequest.InternalName, internalCreateRequest)
                .SetRegion(Regions.AllRegions)
                .SetElement(Elements.AllElements)
                .SetClass(Classes.AllClasses)
                .CreateCharacter();
        }
        catch (Exception e)
        {
            throw new InvalidModdableObjectException($"Failed to create character: {e.Message}", e);
        }


        // If character was successfully created, now we can copy the image to the correct folder if it exists

        if (sourceImage is not null)
        {
            try
            {
                var destinationImagePath = _gameSettingsManager.CreateCustomCharacterImagePath(character.InternalName, sourceImage.Extension);
                sourceImage.CopyTo(destinationImagePath.LocalPath, true);

                if (File.Exists(destinationImagePath.LocalPath))
                    character.ImageUri = destinationImagePath;
            }
            catch (Exception e)
            {
                throw new InvalidModdableObjectException($"Failed to copy custom image: {e.Message}", e);
            }
        }

        character.DefaultCharacter = character.Clone();

        try
        {
            await _gameSettingsManager.AddCustomCharacterAsync(character).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            throw new InvalidModdableObjectException($"Failed to save custom character: {e.Message}", e);
        }


        _characters.Add(character);

        return character;
    }

    /// <summary>
    ///     二开：为识别不到的 Mod 文件夹创建（或复用）一个占位角色，头像用 OMniX 吉祥物。
    ///     这样未知 Mod 也能有自己的角色卡片，而不是全部塞进“其他角色”。
    /// </summary>
    public async Task<ICharacter?> GetOrCreatePlaceholderCharacterAsync(string folderName)
    {
        if (folderName.IsNullOrEmpty())
            return null;

        // 二开：以前只比 InternalName 和 DisplayName 的精确写法，于是「爱弥斯」这类
        // 手写目录名会再建一个同名角色 —— 内置条目（英文内部名 + 中文显示名）和它
        // 在角色墙上并排出现两份。现在按归一化名字比：大小写、空格、标点、全角半角
        // 都不算差别，认识的名字直接复用，不再新建。
        var normalizedFolderName = ModFolderHelpers.NormalizeName(folderName);

        var existing = GetAllModdableObjects(GetOnly.Both)
            .OfType<ICharacter>()
            .FirstOrDefault(x =>
                x.InternalName.Id.Equals(folderName, StringComparison.OrdinalIgnoreCase) ||
                x.DisplayName.Equals(folderName, StringComparison.Ordinal) ||
                (!normalizedFolderName.IsNullOrEmpty() &&
                 (ModFolderHelpers.NormalizeName(x.DisplayName) == normalizedFolderName ||
                  ModFolderHelpers.NormalizeName(x.InternalName.Id) == normalizedFolderName ||
                  x.Keys.Any(key => ModFolderHelpers.NormalizeName(key) == normalizedFolderName))));

        if (existing is not null)
            return existing;

        Uri? image = null;

        try
        {
            var placeholderImagePath = Path.Combine(_assetsDirectory.FullName, "Images", "Characters", "OMniX.png");
            if (File.Exists(placeholderImagePath))
                image = new Uri(placeholderImagePath);
        }
        catch (Exception e)
        {
            _logger.Error(e, "Could not resolve placeholder character image");
        }

        var request = new CreateCharacterRequest
        {
            InternalName = new InternalName(folderName),
            DisplayName = folderName,
            Rarity = 0,
            Keys = new[] { folderName },
            ModFilesName = folderName,
            Image = image
        };

        try
        {
            return await CreateCharacterAsync(request).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.Error(e, "Could not create placeholder character for {FolderName}", folderName);
            return null;
        }
    }

    private readonly JsonSerializerSettings _jsonCharacterExportSettings = new()
    {
        Formatting = Formatting.Indented,
        TypeNameHandling = TypeNameHandling.Auto,
        NullValueHandling = NullValueHandling.Ignore,
        TypeNameAssemblyFormatHandling = TypeNameAssemblyFormatHandling.Simple,
        Converters = new List<JsonConverter> { new StringEnumConverter() }
    };

    public async Task<(string json, ICharacter character)> CreateJsonCharacterExportAsync(CreateCharacterRequest characterRequest)
    {
        var internalCreateRequest = new JsonCustomCharacter()
        {
            DisplayName = characterRequest.DisplayName,
            Keys = characterRequest.Keys?.ToArray(),
            Class = characterRequest.Class,
            Element = characterRequest.Element,
            Image = characterRequest.Image?.LocalPath,
            IsMultiMod = characterRequest.IsMultiMod,
            Region = characterRequest.Region?.ToArray(),
            ModFilesName = characterRequest.ModFilesName,
            Rarity = characterRequest.Rarity,
            ReleaseDate = characterRequest.ReleaseDate?.ToString("O")
        };

        if (characterRequest.Image is not null)
        {
            if (!characterRequest.Image.IsFile || !File.Exists(characterRequest.Image.LocalPath))
                throw new InvalidModdableObjectException("Image must be a valid existing filesystem file");

            var imageExtension = Path.GetExtension(characterRequest.Image.LocalPath);

            if (imageExtension.IsNullOrEmpty())
                throw new InvalidModdableObjectException("Image must have an extension");

            if (Constants.SupportedImageExtensions.All(x => x != imageExtension))
                throw new InvalidModdableObjectException("Image must have a supported extension. Supported extensions are: " +
                                                         string.Join(", ", Constants.SupportedImageExtensions));
        }


        Character character;
        try
        {
            character = Character
                .FromJson(characterRequest.InternalName, internalCreateRequest)
                .SetRegion(Regions.AllRegions)
                .SetElement(Elements.AllElements)
                .SetClass(Classes.AllClasses)
                .CreateCharacter();
        }
        catch (Exception e)
        {
            throw new InvalidModdableObjectException($"Failed to create character: {e.Message}", e);
        }

        var isValidImage = characterRequest.Image is not null && characterRequest.Image.IsFile && File.Exists(characterRequest.Image.LocalPath);


        var jsonCharacter = new JsonCharacter()
        {
            InternalName = character.InternalName.Id,
            DisplayName = character.DisplayName.IsNullOrEmpty() ? null : character.DisplayName,
            Keys = character.Keys.Count == 0 ? null : character.Keys.ToArray(),
            Class = Class.NoneClass().Equals(character.Class) ? null : character.Class.InternalName.Id,
            Element = Element.NoneElement().Equals(character.Element) ? null : character.Element.InternalName.Id,
            Region = character.Regions.Count == 0 ? null : character.Regions.Select(x => x.InternalName.Id).ToArray(),
            Image = isValidImage
                ? character.InternalName + Path.GetExtension(characterRequest.Image!.LocalPath)
                : null,
            IsMultiMod = character.IsMultiMod ? true : null,
            ModFilesName = character.ModFilesName.IsNullOrEmpty() ? null : character.ModFilesName,
            Rarity = character.Rarity,
            ReleaseDate = character.ReleaseDate?.ToString("O").Split('.').ElementAtOrDefault(0),
            InGameSkins = null
        };

        if (isValidImage)
            character.ImageUri = character.ImageUri = characterRequest.Image;

        var json = JsonConvert.SerializeObject(jsonCharacter, _jsonCharacterExportSettings);

        return (json, character);
    }

    // TODO: Not happy with this, should consider reworking custom characters and overrides
    public async Task<ICharacter> EditCustomCharacterAsync(InternalName internalName, EditCustomCharacterRequest characterRequest)
    {
        var character = GetAllModdableObjectsAsCategory<ICharacter>(GetOnly.Both)
            .Where(c => c.IsCustomModObject)
            .FirstOrDefault(c => c.InternalNameEquals(internalName));

        if (character is null)
            throw new ModObjectNotFoundException($"Character with internal name {internalName} not found");


        if (character is not Character customCharacter)
            throw new InvalidModdableObjectException("Currently only characters are supported");

        if (!characterRequest.AnyValuesSet)
        {
            _logger.Warning("No values were set for editing character {InternalName}", internalName);
            return customCharacter;
        }

        var revertsIfError = new List<Action>();

        if (characterRequest.DisplayName.IsSet)
        {
            revertsIfError.Add(() => character.DisplayName = character.DefaultCharacter.DisplayName);
            character.DisplayName = characterRequest.DisplayName;
        }

        if (characterRequest.IsMultiMod.IsSet)
        {
            revertsIfError.Add(() => character.IsMultiMod = character.DefaultCharacter.IsMultiMod);
            character.IsMultiMod = characterRequest.IsMultiMod;
        }

        if (characterRequest.Keys.IsSet)
        {
            revertsIfError.Add(() => character.Keys = character.DefaultCharacter.Keys);
            character.Keys = characterRequest.Keys.ValueToSet;
        }

        // 二开：修改所属属性。空字符串 = 「其他」（无属性）。
        if (characterRequest.Element.IsSet)
        {
            revertsIfError.Add(() => customCharacter.Element = character.DefaultCharacter.Element);

            var elementName = characterRequest.Element.ValueToSet;

            customCharacter.Element = elementName.IsNullOrEmpty()
                ? Element.NoneElement()
                : Elements.AllElements.FirstOrDefault(e => e.InternalNameEquals(elementName))
                  ?? Element.NoneElement();
        }


        try
        {
            await _gameSettingsManager.ReplaceCustomCharacterAsync(character).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.Error(e, "Failed to edit custom character {InternalName}", internalName);
            revertsIfError.ForEach(revert => revert());
            throw;
        }

        // No revert if error after this point
        if (characterRequest.Image.IsSet)
        {
            try
            {
                await _gameSettingsManager.SetCustomCharacterImageAsync(character, characterRequest.Image).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to update image for custom character {InternalName}", internalName);
            }
        }

        customCharacter.DefaultCharacter = customCharacter.Clone();
        return customCharacter;
    }

    public async Task<ICharacter> DeleteCustomCharacterAsync(InternalName internalName)
    {
        var character = GetAllModdableObjectsAsCategory<ICharacter>(GetOnly.Both)
            .Where(c => c.IsCustomModObject)
            .FirstOrDefault(c => c.InternalNameEquals(internalName));

        if (character is null)
            throw new ModObjectNotFoundException($"Character with internal name {internalName} not found");


        await _gameSettingsManager.DeleteCustomCharacterAsync(character.InternalName).ConfigureAwait(false);

        var result = _characters.Remove(character);

        if (!result)
            _logger.Warning("Failed to remove character {InternalName} from internal GameService list", internalName);

        return character;
    }

    public ICharacter? QueryCharacter(string keywords, IEnumerable<ICharacter>? restrictToCharacters = null,
        int minScore = 100)
    {
        var searchResult = QueryCharacters(keywords, restrictToCharacters, minScore);

        return searchResult.Any(kv => kv.Value >= minScore) ? searchResult.MaxBy(x => x.Value).Key : null;
    }

    public ICharacter? GetCharacterByIdentifier(string internalName, bool includeDisabledCharacters = false)
    {
        var characters =
            GetAllModdableObjectsAsCategory<ICharacter>(includeDisabledCharacters ? GetOnly.Both : GetOnly.Enabled);

        return characters.FirstOrDefault(x => x.InternalNameEquals(internalName));
    }

    public IModdableObject? GetModdableObjectByIdentifier(InternalName? internalName,
        GetOnly getOnlyStatus = GetOnly.Enabled)
    {
        return GetAllModdableObjects(getOnlyStatus).FirstOrDefault(x => x.InternalNameEquals(internalName));
    }


    public Dictionary<ICharacter, int> QueryCharacters(string searchQuery,
        IEnumerable<ICharacter>? restrictToCharacters = null, int minScore = 100,
        bool includeDisabledCharacters = false)
    {
        var searchResult = new Dictionary<ICharacter, int>();
        searchQuery = searchQuery.ToLower().Trim();

        var charactersToSearch = restrictToCharacters ?? (includeDisabledCharacters
            ? GetAllModdableObjectsAsCategory<ICharacter>(GetOnly.Both)
            : GetAllModdableObjectsAsCategory<ICharacter>());

        foreach (var character in charactersToSearch)
        {
            var result = GetBaseSearchResult(searchQuery, character);

            // A character can have multiple keys, so we take the best one. The keys are only used to help with searching
            if (character.Keys.Count > 0)
            {
                var bestKeyMatch = character.Keys.Max(key => Fuzz.Ratio(key, searchQuery));
                result += bestKeyMatch;
            }

            if (character.Keys.Any(key => key.Equals(searchQuery, StringComparison.CurrentCultureIgnoreCase)))
                result += 100;

            if (result < minScore) continue;

            searchResult.Add(character, result);
        }

        return searchResult;
    }


    public Dictionary<IModdableObject, int> QueryModdableObjects(string searchQuery, ICategory? category = null,
        int minScore = 100)
    {
        var searchResult = new Dictionary<IModdableObject, int>();
        searchQuery = searchQuery.ToLower().Trim();


        if (category?.ModCategory == ModCategory.Character)
            return QueryCharacters(searchQuery, GetAllModdableObjectsAsCategory<ICharacter>(), minScore)
                .ToDictionary(x => x.Key as IModdableObject, x => x.Value);


        var charactersToSearch = category is null
            ? GetAllModdableObjects()
            : GetModdableObjects(category);


        foreach (var moddableObject in charactersToSearch)
        {
            var result = GetBaseSearchResult(searchQuery, moddableObject);

            if (result < minScore) continue;

            searchResult.Add(moddableObject, result);
        }

        return searchResult;
    }

    private static int GetBaseSearchResult(string searchQuery, INameable character)
    {
        var loweredDisplayName = character.DisplayName.ToLower();

        var result = 0;

        // If the search query contains the display name, we give it a lot of points
        var sameChars = loweredDisplayName.Split().Count(searchQuery.Contains);
        result += sameChars * 60;

        var splitNames = loweredDisplayName.Split();
        var sameStartChars = 0;
        var bestResultOfNames = 0;
        // This loop will give points for each name that starts with the same chars as the search query
        foreach (var name in splitNames)
        {
            sameStartChars = 0;
            foreach (var @char in searchQuery)
            {
                if (name.ElementAtOrDefault(sameStartChars) == default(char)) continue;

                if (name[sameStartChars] != @char) continue;

                sameStartChars++;
                if (sameStartChars > bestResultOfNames)
                    bestResultOfNames = sameStartChars;
            }
        }

        result += sameStartChars * 11; // Give more points for same start chars

        result += loweredDisplayName.Split(' ', options: StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Max(name => Fuzz.PartialRatio(name, searchQuery)); // Do a partial ratio for each name
        return result;
    }


    public List<IGameElement> GetElements() => Elements.AllElements.ToList();

    public List<IGameClass> GetClasses() => Classes.AllClasses.ToList();

    public List<IRegion> GetRegions() => Regions.AllRegions.ToList();

    [Obsolete($"Use {nameof(GetAllModdableObjectsAsCategory)} instead")]
    public List<ICharacter> GetCharacters(bool includeDisabled = false) =>
        includeDisabled ? _characters.GetOfType(GetOnly.Both).ToList() : _characters.WhereEnabled().ToList();

    [Obsolete($"Use {nameof(GetAllModdableObjectsAsCategory)} instead")]
    public List<ICharacter> GetDisabledCharacters() => _characters.WhereDisabled().ToList();

    public List<ICategory> GetCategories() => new(_categories);


    public bool IsMultiMod(IModdableObject moddableObject) =>
        moddableObject.IsMultiMod || IsMultiMod(moddableObject.InternalName);

    private static bool IsMultiMod(string modInternalName)
    {
        var legacyPredefinedMultiMod = new List<string> { "gliders", "weapons", "others" };

        return legacyPredefinedMultiMod.Any(name => name.Equals(modInternalName, StringComparison.OrdinalIgnoreCase));
    }

    private async Task InitializeGameInfoAsync()
    {
        const string gameFileName = "game.json";
        var gameFilePath = Path.Combine(_assetsDirectory.FullName, gameFileName);
        if (!File.Exists(gameFilePath))
            throw new FileNotFoundException($"{gameFileName} File not found at path: {gameFilePath}");

        var jsonGameInfo =
            JsonSerializer.Deserialize<JsonGame>(await File.ReadAllTextAsync(gameFilePath).ConfigureAwait(false));

        if (jsonGameInfo is null)
            throw new InvalidOperationException($"{gameFilePath} file is empty");

        GameInfo = new GameInfo(jsonGameInfo, _assetsDirectory);
    }

    private async Task InitializeRegionsAsync()
    {
        var regionFileName = "regions.json";
        var regionsFilePath = Path.Combine(_assetsDirectory.FullName, regionFileName);

        if (!File.Exists(regionsFilePath))
            throw new FileNotFoundException($"{regionFileName} File not found at path: {regionsFilePath}");

        var regions =
            JsonSerializer.Deserialize<IEnumerable<JsonRegion>>(
                await File.ReadAllTextAsync(regionsFilePath).ConfigureAwait(false),
                _jsonSerializerOptions) ?? throw new InvalidOperationException("Regions file is empty");

        Regions = Regions.InitializeRegions(regions);

        if (LanguageOverrideAvailable())
            await MapDisplayNames(regionFileName, Regions.AllRegions).ConfigureAwait(false);
    }

    private async Task InitializeCharactersAsync()
    {
        const string characterFileName = "characters.json";
        var imageFolderName = Path.Combine(_assetsDirectory.FullName, "Images", "Characters");
        var characterSkinPath = Path.Combine(_assetsDirectory.FullName, "Images", "AltCharacterSkins");

        var jsonCharacters = await SerializeAsync<JsonCharacter>(characterFileName).ConfigureAwait(false);
        var customSettings = await _gameSettingsManager.ReadSettingsAsync().ConfigureAwait(false);

        foreach (var jsonCharacter in jsonCharacters)
        {
            var character = Character
                .FromJson(jsonCharacter)
                .SetRegion(Regions.AllRegions)
                .SetElement(Elements.AllElements)
                .SetClass(Classes.AllClasses)
                .CreateCharacter(imageFolder: imageFolderName, characterSkinImageFolder: characterSkinPath);

            _characters.Add(character);

            if (!_options.CharacterSkinsAsCharacters) continue;

            foreach (var skin in character.ClearAndReturnSkins())
            {
                var newCharacter = character.FromCharacterSkin(skin);
                _characters.Add(newCharacter);
            }
        }


        _characters.Insert(0, getOthersCharacter());

        // 二开：不再内置「Gliders」「Weapons」两个伪角色。
        // 它们只是用来承载「滑翔翼 / 武器」这类非角色 Mod 的占位格子，
        // 实际用不到，却在角色管理里一直占两个空位。
        // 两个类本身（getGlidersCharacter / getWeaponsCharacter）保留，
        // 内部名仍用于识别这些文件夹，避免影响已有 Mod 的归属判断。

        if (LanguageOverrideAvailable())
            await MapDisplayNames(characterFileName, _characters.ToEnumerable()).ConfigureAwait(false);

        foreach (var enableableCharacter in _characters)
        {
            var character = enableableCharacter.ModdableObject;
            var characterOverride = customSettings.CharacterOverrides.FirstOrDefault(x =>
                x.Key.Equals(character.InternalName.Id, StringComparison.OrdinalIgnoreCase)).Value;

            if (characterOverride is null) continue;

            await MapCustomOverrides(character, characterOverride).ConfigureAwait(false);

            if (characterOverride?.IsDisabled is not null && characterOverride.IsDisabled.Value)
            {
                enableableCharacter.IsEnabled = false;
            }
        }

        _logger.Information("角色初始化：共 {Count} 个条目，皮肤作为独立角色={SkinsAsCharacters}，带皮肤的角色 {WithSkins} 个",
            _characters.Count, _options.CharacterSkinsAsCharacters,
            jsonCharacters.Count(c => c.InGameSkins is { Length: > 0 }));

        _categories.Add(Category.CreateForCharacter());
    }

    private async Task InitializeNpcsAsync()
    {
        var npcFileName = "npcs.json";
        var imageFolderName = Path.Combine(_assetsDirectory.FullName, "Images", "Npcs");

        var jsonNpcs = await SerializeAsync<JsonNpc>(npcFileName).ConfigureAwait(false);

        foreach (var jsonNpc in jsonNpcs)
        {
            var npc = Npc.FromJson(jsonNpc, imageFolderName);

            _npcs.Add(npc);
        }

        if (LanguageOverrideAvailable())
            await MapDisplayNames(npcFileName, _npcs.ToEnumerable()).ConfigureAwait(false);

        if (_npcs.Any())
            _categories.Add(Category.CreateForNpc());
    }

    private async Task InitializeObjectsAsync()
    {
        var objectFileName = "objects.json";
        var imageFolderName = Path.Combine(_assetsDirectory.FullName, "Images",
            Path.GetFileNameWithoutExtension(objectFileName));

        var objects = await BaseModdableObjectMapper(objectFileName, imageFolderName, Category.CreateForObjects())
            .ConfigureAwait(false);

        if (LanguageOverrideAvailable())
            await MapDisplayNames(objectFileName, objects).ConfigureAwait(false);

        if (objects.Any())
        {
            _categories.Add(Category.CreateForObjects());
            foreach (var moddableObject in objects)
                _gameObjects.Add(new GameObject(moddableObject));
        }
        else
            _logger.Debug("No gameObjects found in {ObjectFileName}", objectFileName);
    }

    //private async Task InitializeGlidersAsync()
    private async Task InitializeWeaponsAsync()
    {
        if (!Classes.AllClasses.Any())
            throw new InvalidOperationException("Classes must be initialized before weapons");

        const string weaponFileName = "weapons.json";
        var imageFolderName = Path.Combine(_assetsDirectory.FullName, "Images", "Weapons");
        var jsonWeapons = await SerializeAsync<JsonWeapon>(weaponFileName).ConfigureAwait(false);

        foreach (var jsonWeapon in jsonWeapons)
        {
            var weapon = Weapon.FromJson(jsonWeapon, imageFolderName, jsonWeapon.Rarity, Classes.AllClasses);

            _weapons.Add(new Enableable<IWeapon>(weapon));
        }

        if (LanguageOverrideAvailable())
            await MapDisplayNames(weaponFileName, _weapons.ToEnumerable()).ConfigureAwait(false);

        if (_weapons.Any())
            _categories.Add(Category.CreateForWeapons());
    }
    //private async Task InitializeCustomAsync()


    private async Task InitializeClassesAsync()
    {
        const string classFileName = "weaponClasses.json";

        var classes = await SerializeAsync<JsonClasses>(classFileName).ConfigureAwait(false);

        Classes = new Classes("Classes");

        Classes.Initialize(classes, _assetsDirectory.FullName);

        if (LanguageOverrideAvailable())
            await MapDisplayNames(classFileName, Classes.AllClasses).ConfigureAwait(false);
    }

    private async Task InitializeElementsAsync()
    {
        const string elementsFileName = "elements.json";

        var elements = await SerializeAsync<JsonElement>(elementsFileName).ConfigureAwait(false);

        Elements = new Elements("Elements");

        Elements.Initialize(elements, _assetsDirectory.FullName);

        if (LanguageOverrideAvailable())
            await MapDisplayNames(elementsFileName, Elements.AllElements).ConfigureAwait(false);
    }

    private async Task MapCategoriesLanguageOverrideAsync()
    {
        const string categoriesFileName = "categories.json";

        if (LanguageOverrideAvailable())
            await MapDisplayNames(categoriesFileName, GetCategories()).ConfigureAwait(false);
    }

    private async Task InitializeCustomCharactersAsync()
    {
        var allCharacters = GetAllModdableObjectsAsCategory<ICharacter>(GetOnly.Both).ToList();
        var otherModdableObjects = GetAllModdableObjects(GetOnly.Both).Except(allCharacters).ToList();

        var customSettings = await _gameSettingsManager.ReadSettingsAsync().ConfigureAwait(false);

        var customCharacters = customSettings.CustomCharacters;

        foreach (var (internalName, jsonCustomCharacter) in customCharacters)
        {
            // Check against legacy predefined multi mods
            if (getOthersCharacter().InternalName.Equals(internalName) ||
                getGlidersCharacter().InternalName.Equals(internalName) ||
                getWeaponsCharacter().InternalName.Equals(internalName))
            {
                _logger.Error("Internal name {InternalName} is reserved for predefined multi mods. However, a custom character was found using it.",
                    internalName);
                continue;
            }

            var otherModConflict = otherModdableObjects.FirstOrDefault(x => x.InternalNameEquals(internalName));

            if (otherModConflict is not null)
            {
                _logger.Warning(
                    "Internal name {InternalName} is used by another moddable object type. However, a custom character was found using it. OMniX will prioritize custom character",
                    internalName);
                _duplicateInternalNames.Add(otherModConflict);

                switch (otherModConflict)
                {
                    case INpc npc:
                        _npcs.Remove(npc);
                        break;
                    case IGameObject gameObject:
                        _gameObjects.Remove(gameObject);
                        break;
                    case IWeapon weapon:
                        _weapons.Remove(weapon);
                        break;
#if DEBUG
                    default:
                        throw new InvalidOperationException(
                            $"Unknown moddable object type {otherModConflict.GetType()} for internal name {internalName}");
#endif
                }
            }

            // 二开：自定义角色优先于内置条目。以前只按 InternalName 判重，
            // 而内置条目是英文内部名、显示名才是中文，用户手加的「爱弥斯」
            // 内部名就是中文，两边对不上 → 角色墙上出现两份同名角色。
            // 这里再按归一化显示名比一次。
            var normalizedCustomDisplayName = ModFolderHelpers.NormalizeName(jsonCustomCharacter.DisplayName);

            var existingCharacter = allCharacters.FirstOrDefault(x => x.InternalNameEquals(internalName))
                                    ?? allCharacters.FirstOrDefault(x =>
                                        !normalizedCustomDisplayName.IsNullOrEmpty() &&
                                        ModFolderHelpers.NormalizeName(x.DisplayName) == normalizedCustomDisplayName);

            // For characters category, custom characters override existing characters
            if (existingCharacter is not null)
            {
                _duplicateInternalNames.Add(existingCharacter);
                _characters.Remove(existingCharacter);

                _logger.Warning(
                    "Custom character found with internal name {InternalName}. However a predefined character also exists. OMniX will prioritize custom character",
                    internalName);
            }


            var character = Character
                .FromJson(internalName, jsonCustomCharacter)
                .SetRegion(Regions.AllRegions)
                .SetElement(Elements.AllElements)
                .SetClass(Classes.AllClasses)
                .CreateCharacter(imageFolder: _gameSettingsManager.CustomCharacterImageFolder.FullName);


            _characters.Add(character);
        }

        try
        {
            await _gameSettingsManager.CleanupUnusedImagesAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Debugger.Break();
            _logger.Error(e, "Failed to cleanup unused images");
        }
    }

    [MemberNotNullWhen(true, nameof(_languageOverrideDirectory))]
    private bool LanguageOverrideAvailable()
    {
        var currentLanguage = _localizer.CurrentLanguage;

        _languageOverrideDirectory =
            new DirectoryInfo(Path.Combine(_assetsDirectory.FullName, "Languages", currentLanguage.LanguageCode));

        if (currentLanguage.LanguageCode == "en-us")
            return false;


        return _languageOverrideDirectory.Exists && _languageOverrideDirectory.GetFiles().Any();
    }


    private Task<IEnumerable<T>> SerializeAsync<T>(string fileName, bool throwIfNotFound = true)
    {
        var objFilePath = Path.Combine(_assetsDirectory.FullName, fileName);

        return SerializeFileAsync<T>(filePath: objFilePath, throwIfNotFound: throwIfNotFound);
    }

    private async Task<IEnumerable<T>> SerializeFileAsync<T>(string filePath, bool throwIfNotFound = true)
    {
        if (!File.Exists(filePath))
        {
            if (throwIfNotFound)
                throw new FileNotFoundException($"File not found at path: {filePath}");
            else
                return Array.Empty<T>();
        }

        return JsonSerializer.Deserialize<IEnumerable<T>>(
            await File.ReadAllTextAsync(filePath).ConfigureAwait(false),
            _jsonSerializerOptions) ?? throw new InvalidOperationException($"{filePath} is empty");
    }

    public string OtherCharacterInternalName => "Others";

    private Character getOthersCharacter()
    {
        var character = new Character
        {
            //Id = _otherCharacterId,
            InternalName = new InternalName(OtherCharacterInternalName),
            DisplayName = OtherCharacterInternalName,
            ReleaseDate = DateTime.MinValue,
            Rarity = -1,
            Regions = new List<IRegion>(),
            Keys = new[] { "others", "unknown" },
            ImageUri = new Uri(Path.Combine(_assetsDirectory.FullName, "Images", "Characters", "Others.png")),
            Element = Elements.AllElements.First(),
            Class = Classes.AllClasses.First(),
            IsMultiMod = true
        };
        AddDefaultSkin(character);
        return character;
    }

    public string GlidersCharacterInternalName => "Gliders";

    private Character getGlidersCharacter()
    {
        var character = new Character
        {
            //Id = _glidersCharacterId,
            InternalName = new InternalName(GlidersCharacterInternalName),
            DisplayName = GlidersCharacterInternalName,
            ReleaseDate = DateTime.MinValue,
            Rarity = -1,
            Regions = new List<IRegion>(),
            Keys = new[] { "gliders", "glider", "wings" },
            ImageUri = new Uri(Path.Combine(_assetsDirectory.FullName, "Images", "Characters",
                "Gliders.webp")),
            Element = Elements.AllElements.First(),
            Class = Classes.AllClasses.First(),
            IsMultiMod = true
        };
        AddDefaultSkin(character);
        return character;
    }

    public string WeaponsCharacterInternalName => "Weapons";

    private Character getWeaponsCharacter()
    {
        var character = new Character
        {
            //Id = _weaponsCharacterId,
            InternalName = new InternalName(WeaponsCharacterInternalName),
            DisplayName = WeaponsCharacterInternalName,
            ReleaseDate = DateTime.MinValue,
            Rarity = -1,
            Regions = new List<IRegion>(),
            Keys = new[] { "weapon", "claymore", "sword", "polearm", "catalyst", "bow" },
            ImageUri = new Uri(Path.Combine(_assetsDirectory.FullName, "Images", "Characters",
                "Weapons.webp")),
            Element = Elements.AllElements.First(),
            Class = Classes.AllClasses.First(),
            IsMultiMod = true
        };

        AddDefaultSkin(character);
        return character;
    }

    private void AddDefaultSkin(ICharacter character)
    {
        character.Skins.Add(new CharacterSkin(character)
        {
            InternalName = new InternalName("Default_" + character.InternalName),
            ModFilesName = "",
            DisplayName = "Default",
            Rarity = character.Rarity,
            ReleaseDate = character.ReleaseDate,
            Character = character,
            IsDefault = true
        });
    }


    private async Task MapDisplayNames(string fileName, IEnumerable<INameable> nameables)
    {
        var filePath = Path.Combine(_languageOverrideDirectory!.FullName, fileName);

        if (!File.Exists(filePath))
        {
            _logger.Debug("File {FileName} not found at path: {FilePath}, no translation available", fileName,
                filePath);
            return;
        }

        var json = JsonSerializer.Deserialize<ICollection<JsonOverride>>(
            await File.ReadAllTextAsync(filePath).ConfigureAwait(false),
            _jsonSerializerOptions);

        if (json is null)
            return;

        foreach (var nameable in nameables)
        {
            var jsonOverride = json.FirstOrDefault(x => nameable.InternalNameEquals(x.InternalName));
            if (jsonOverride is null)
            {
                _logger.Debug("Nameable {NameableName} not found in {FilePath}", nameable.InternalName, filePath);
                continue;
            }

            if (!jsonOverride.DisplayName.IsNullOrEmpty())
            {
                nameable.DisplayName = jsonOverride.DisplayName;
            }


            if (nameable is IImageSupport imageSupportedValue && !jsonOverride.Image.IsNullOrEmpty())
                _logger.Warning("Image override is not implemented");

            if (nameable is ICategory category && !jsonOverride.DisplayNamePlural.IsNullOrEmpty())
            {
                category.DisplayNamePlural = jsonOverride.DisplayNamePlural;
            }

            if (nameable is not ICharacter character) continue;

            character.Skins.ForEach(skin =>
            {
                var skinOverride =
                    jsonOverride?.InGameSkins?.FirstOrDefault(x =>
                        x.InternalName is not null &&
                        skin.InternalNameEquals(x.InternalName));

                if (skinOverride is null)
                {
                    _logger.Debug("Skin {SkinName} not found in {FilePath}", skin.InternalName, filePath);
                    return;
                }

                if (skinOverride.DisplayName.IsNullOrEmpty()) return;

                skin.DisplayName = skinOverride.DisplayName;

                if (skinOverride.Image.IsNullOrEmpty()) return;
                _logger.Warning("Image override is not implemented for character skins");
            });

            if (jsonOverride.RemoveExistingKeys is not null && jsonOverride.Keys is not null &&
                jsonOverride.Keys.Count != 0)
            {
                if (jsonOverride.RemoveExistingKeys.Value)
                {
                    character.Keys.Clear();
                }

                foreach (var jsonOverrideKey in jsonOverride.Keys)
                {
                    if (character.Keys.Contains(jsonOverrideKey)) continue;
                    character.Keys.Add(jsonOverrideKey);
                }
            }
        }
    }

    /// <summary>
    ///     二开：按内部名找属性。找不到或传空，都当作「其他」（无属性）。
    /// </summary>
    private IGameElement ResolveElementByName(string? elementName) =>
        elementName.IsNullOrEmpty()
            ? Element.NoneElement()
            : Elements.AllElements.FirstOrDefault(e => e.InternalNameEquals(elementName))
              ?? Element.NoneElement();

    private async Task MapCustomOverrides(ICharacter character, JsonCharacterOverride @override)
    {
        if (!@override.DisplayName.IsNullOrEmpty())
            character.DisplayName = @override.DisplayName;

        if (@override.IsMultiMod is not null)
            character.IsMultiMod = @override.IsMultiMod.Value;

        if (@override.Keys is not null)
            character.Keys = @override.Keys.ToList();

        // 二开：属性覆盖。空字符串表示「其他」（无属性）。
        if (@override.Element is not null && character is Character characterWithElement)
            characterWithElement.Element = ResolveElementByName(@override.Element);

        if (!@override.Image.IsNullOrEmpty())
        {
            // Used to save a full image path before, now only the filename is saved, need to check both cases

            var uri = Uri.TryCreate(@override.Image, UriKind.Absolute, out var urii) ? urii : null;

            if (uri is not null)
            {
                character.ImageUri = uri;
            }
            else
            {
                var imagePath = await _gameSettingsManager.GetCharacterImageOverrideAsync(character.InternalName).ConfigureAwait(false);
                character.ImageUri = imagePath;
            }
        }
    }

    private async void LanguageChangedHandler(object? sender, EventArgs args)
    {
        if (!_initialized)
            return;

        _logger.Debug("Language changed to {Language}", _localizer.CurrentLanguage.LanguageCode);

        _languageOverrideDirectory =
            new DirectoryInfo(Path.Combine(_assetsDirectory.FullName, "Languages",
                _localizer.CurrentLanguage.LanguageCode));

        if (_localizer.CurrentLanguage.LanguageCode == "en-us")
        {
            _languageOverrideDirectory = new DirectoryInfo(Path.Combine(_assetsDirectory.FullName));
        }


        await MapDisplayNames("characters.json", _characters.ToEnumerable()).ConfigureAwait(false);
        await MapDisplayNames("npcs.json", _npcs.ToEnumerable()).ConfigureAwait(false);
        await MapDisplayNames("elements.json", Elements.AllElements).ConfigureAwait(false);
        await MapDisplayNames("weaponClasses.json", Classes.AllClasses).ConfigureAwait(false);
        await MapDisplayNames("regions.json", Regions.AllRegions).ConfigureAwait(false);
    }

    private async Task<IModdableObject[]> BaseModdableObjectMapper(string jsonFileName, string imageFolder,
        ICategory category)
    {
        var jsonBaseModdableObjects = await SerializeAsync<JsonBaseModdableObject>(jsonFileName).ConfigureAwait(false);

        var list = new List<IModdableObject>();

        foreach (var jsonBaseModdableObject in jsonBaseModdableObjects)
        {
            var moddableObject = BaseModdableObject
                .FromJson(jsonBaseModdableObject, category, imageFolder);

            list.Add(moddableObject);
        }

        return list.ToArray();
    }

    private void CheckIfDuplicateInternalNameExists()
    {
        var allNameables = GetAllModdableObjects(GetOnly.Both);

        var duplicates = allNameables
            .GroupBy(x => x.InternalName)
            .Where(g => g.Count() > 1)
            .Select(y => y.Key)
            .ToList();

        if (duplicates.Any())
            throw new InvalidOperationException(
                $"Duplicate internal names found: {string.Join(", ", duplicates)}");
    }
}

public class Regions
{
    private readonly List<Region> _regions;
    public IReadOnlyCollection<IRegion> AllRegions => _regions;

    private Regions(List<Region> regions)
    {
        _regions = regions;
    }

    internal static Regions InitializeRegions(IEnumerable<JsonRegion> regions)
    {
        var regionsList = new List<Region>();
        foreach (var region in regions)
        {
            if (string.IsNullOrWhiteSpace(region.InternalName) ||
                string.IsNullOrWhiteSpace(region.DisplayName))
                throw new InvalidOperationException("Region has invalid data");

            regionsList.Add(new Region(region.InternalName, region.DisplayName));
        }

        return new Regions(regionsList);
    }

    internal void InitializeLanguageOverrides(IEnumerable<JsonRegion> regions)
    {
        foreach (var region in regions)
        {
            var regionToOverride = _regions.FirstOrDefault(x => x.InternalName == region.InternalName);
            if (regionToOverride == null)
            {
                Log.Debug("Region {RegionName} not found in regions list", region.InternalName);
                continue;
            }

            if (string.IsNullOrWhiteSpace(region.DisplayName))
            {
                Log.Warning("Region {RegionName} has invalid display name", region.InternalName);
                continue;
            }

            regionToOverride.DisplayName = region.DisplayName;
        }
    }
}

internal class Classes : BaseMapper<Class>
{
    public IReadOnlyList<IGameClass> AllClasses => Values;

    public Classes(string name) : base(name)
    {
        Values.Add(new Class()
        {
            DisplayName = "None",
            InternalName = new InternalName("None")
        });
    }
}

internal class Elements : BaseMapper<Element>
{
    public IReadOnlyList<IGameElement> AllElements => Values;

    public Elements(string name) : base(name)
    {
        Values.Add(new Element()
        {
            DisplayName = "None",
            InternalName = new InternalName("None")
        });
    }
}

internal abstract class BaseMapper<T> where T : class, INameable, new()
{
    public string Name { get; }
    protected readonly List<T> Values;

    protected BaseMapper(string name)
    {
        Values = new List<T>();
        Name = name;
    }

    internal void Initialize(IEnumerable<JsonBaseNameable> newValues, string assetsDirectory)
    {
        foreach (var value in newValues)
        {
            if (string.IsNullOrWhiteSpace(value.InternalName) ||
                string.IsNullOrWhiteSpace(value.DisplayName))
                throw new InvalidOperationException($"{Name} has invalid data");

            var newValue = new T()
            {
                DisplayName = value.DisplayName,
                InternalName = new InternalName(value.InternalName)
            };

            // check if T is of type IImageSupport
            if (newValue is IImageSupport imageSupport && value is JsonElement element &&
                !element.Image.IsNullOrEmpty())
            {
                var imageFolder = Path.Combine(assetsDirectory, "Images", Name);

                var imageUri = Uri.TryCreate(Path.Combine(imageFolder, element.Image), UriKind.Absolute,
                    out var uri)
                    ? uri
                    : null;

                if (imageUri is null)
                    Log.Warning("Image {Image} for {Name} {ElementName} is invalid", element.Image, Name,
                        newValue.DisplayName);

                if (!File.Exists(imageUri?.LocalPath ?? string.Empty))
                {
                    Log.Debug("Image {Image} for {Name} {ElementName} does not exist", element.Image, Name,
                        newValue.DisplayName);
                    return;
                }

                imageSupport.ImageUri = imageUri;
            }

            Values.Add(newValue);
        }
    }

    internal void InitializeLanguageOverrides(IEnumerable<JsonBaseNameable> overrideValues)
    {
        foreach (var value in overrideValues)
        {
            var regionToOverride = Values.FirstOrDefault(x => x.InternalName == value.InternalName);
            if (regionToOverride == null)
            {
                Log.Debug("Region {Name} not found in regions list", Name);
                continue;
            }

            if (string.IsNullOrWhiteSpace(value.DisplayName))
            {
                Log.Warning("Region {Name} has invalid display name", Name);
                continue;
            }

            regionToOverride.DisplayName = value.DisplayName;
        }
    }
}

internal sealed class Enableable<T> where T : IModdableObject
{
    public Enableable(T moddableObject, bool isEnabled = true)
    {
        ModdableObject = moddableObject;
        IsEnabled = isEnabled;
    }

    public bool IsEnabled { get; internal set; }
    public T ModdableObject { get; init; }

    public static implicit operator T(Enableable<T> enableable) => enableable.ModdableObject;

    public static implicit operator Enableable<T>(T moddableObject) => new(moddableObject);

    public override string ToString() => $"Enabled: {IsEnabled} | {ModdableObject.InternalName}";
}

internal sealed class EnableableList<T> : List<Enableable<T>> where T : IModdableObject
{
    public EnableableList(IEnumerable<Enableable<T>> enableables) : base(enableables)
    {
    }

    public EnableableList()
    {
    }

    public static implicit operator List<T>(EnableableList<T> enableableList) =>
        enableableList.Select(x => x.ModdableObject).ToList();

    public static implicit operator EnableableList<T>(List<T> moddableObjects) =>
        new(moddableObjects.Select(x => new Enableable<T>(x)));

    public IEnumerable<T> ToEnumerable() => this.Select(x => x.ModdableObject);

    public IEnumerable<T> WhereEnabled() => this.Where(x => x.IsEnabled).Select(x => x.ModdableObject);

    public IEnumerable<T> WhereDisabled() => this.Where(x => !x.IsEnabled).Select(x => x.ModdableObject);

    public IEnumerable<T> GetOfType(GetOnly type) => type switch
    {
        GetOnly.Enabled => WhereEnabled(),
        GetOnly.Disabled => WhereDisabled(),
        _ => ToEnumerable()
    };


    /// <inheritdoc cref="List{T}.Remove"/>
    public bool Remove(T moddableObject)
    {
        var enabledWrapper = this.FirstOrDefault(e => moddableObject.Equals(e.ModdableObject));

        if (enabledWrapper is null)
            return false;

        return base.Remove(enabledWrapper);
    }
}