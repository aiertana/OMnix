using OMniX.Core.GamesService;

namespace OMniX.WinUI.Helpers;

/// <summary>
///     一款游戏自己的配置表单 Schema。布局全游戏共用，标签 / 默认提示 / 识别规则 / 后置选项在这里分开。
///     新游戏要在 GameCatalog 加一条，并在这里补一条 Schema 即可。
/// </summary>
public sealed record GameConfigSchema
{
    public required string GameId { get; init; }
    /// <summary>内部枚举名（WuWa / Genshin / Honkai …），SelectedGameService 用这个</summary>
    public required string CoreName { get; init; }
    public required string DisplayName { get; init; }
    public required string LauncherFolderLabel { get; init; }
    public required string LauncherFolderHint { get; init; }
    public required string LauncherFolderPlaceholder { get; init; }
    public required string ModsFolderLabel { get; init; }
    public required string ImporterName { get; init; }
    public required string ImporterShortName { get; init; }
    public required string ImporterUrl { get; init; }
    public required string[] LauncherExeNames { get; init; }
    public required string[] ImporterExeNames { get; init; }

    /// <summary>后置选项是否可用（原神等按角色拆目录的游戏不需要再整理）</summary>
    public bool ShowReorganizeOption { get; init; } = true;
}

public static class GameConfigSchemas
{
    private static readonly Dictionary<string, GameConfigSchema> ById = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WuWa"] = new()
        {
            GameId = "WuWa",
            CoreName = "WuWa",
            DisplayName = "鸣潮",
            LauncherFolderLabel = "XXMI 启动器目录",
            LauncherFolderHint = "例如：D:\\mod\\XXMI Launcher",
            LauncherFolderPlaceholder = "选择包含 XXMI Launcher.exe 的文件夹",
            ModsFolderLabel = "WWMI Mod 目录",
            ImporterName = "Wuthering Waves Model Importer",
            ImporterShortName = "WWMI",
            ImporterUrl = "https://gamebanana.com/tools/17252",
            LauncherExeNames = ["XXMI Launcher.exe", "launcher.exe"],
            ImporterExeNames = ["WWMI Loader.exe"]
        },
        ["ZZZ"] = new()
        {
            GameId = "ZZZ",
            CoreName = "ZZZ",
            DisplayName = "绝区零",
            LauncherFolderLabel = "ZZMI 启动器目录",
            LauncherFolderHint = "例如：D:\\mod\\XXMI Launcher",
            LauncherFolderPlaceholder = "选择包含 XXMI Launcher.exe 的文件夹",
            ModsFolderLabel = "ZZMI Mod 目录",
            ImporterName = "Zenless Zone Model Importer",
            ImporterShortName = "ZZMI",
            ImporterUrl = "https://gamebanana.com/tools/17467",
            LauncherExeNames = ["XXMI Launcher.exe", "launcher.exe"],
            ImporterExeNames = ["3DMigoto Loader.exe", "ZZZ3dmLoader.exe"]
        },
        ["GI"] = new()
        {
            GameId = "GI",
            CoreName = "Genshin",
            DisplayName = "原神",
            LauncherFolderLabel = "GIMI 启动器目录",
            LauncherFolderHint = "例如：D:\\mod\\XXMI Launcher",
            LauncherFolderPlaceholder = "选择包含 XXMI Launcher.exe 的文件夹",
            ModsFolderLabel = "GIMI Mod 目录",
            ImporterName = "Genshin-Impact-Model-Importer",
            ImporterShortName = "GIMI",
            ImporterUrl = "https://github.com/SilentNightSound/GI-Model-Importer",
            LauncherExeNames = ["XXMI Launcher.exe", "launcher.exe"],
            ImporterExeNames = ["3DMigoto Loader.exe"]
        },
        ["HSR"] = new()
        {
            GameId = "HSR",
            CoreName = "Honkai",
            DisplayName = "崩坏：星穹铁道",
            LauncherFolderLabel = "SRMI 启动器目录",
            LauncherFolderHint = "例如：D:\\mod\\XXMI Launcher",
            LauncherFolderPlaceholder = "选择包含 XXMI Launcher.exe 的文件夹",
            ModsFolderLabel = "SRMI Mod 目录",
            ImporterName = "Star-Rail-Model-Importer",
            ImporterShortName = "SRMI",
            ImporterUrl = "https://github.com/SilentNightSound/SR-Model-Importer",
            LauncherExeNames = ["XXMI Launcher.exe", "launcher.exe"],
            ImporterExeNames = ["3DMigotoLoader.exe"]
        },
        ["Endfield"] = new()
        {
            GameId = "Endfield",
            CoreName = "Endfield",
            DisplayName = "明日方舟终末地",
            LauncherFolderLabel = "EFMI 启动器目录",
            LauncherFolderHint = "例如：D:\\mod\\XXMI Launcher",
            LauncherFolderPlaceholder = "选择包含 XXMI Launcher.exe 的文件夹",
            ModsFolderLabel = "EFMI Mod 目录",
            ImporterName = "Endfield Model Importer",
            ImporterShortName = "EFMI",
            ImporterUrl = "https://gamebanana.com/",
            LauncherExeNames = ["XXMI Launcher.exe", "launcher.exe"],
            ImporterExeNames = ["XXMI Launcher.exe", "3DMigoto Loader.exe"]
        },
        ["Neverness"] = new()
        {
            GameId = "Neverness",
            CoreName = "Neverness",
            DisplayName = "异环",
            LauncherFolderLabel = "NEMI 启动器目录",
            LauncherFolderHint = "例如：D:\\mod\\XXMI Launcher",
            LauncherFolderPlaceholder = "选择包含 XXMI Launcher.exe 的文件夹",
            ModsFolderLabel = "NEMI Mod 目录",
            ImporterName = "Neverness Model Importer",
            ImporterShortName = "NEMI",
            ImporterUrl = "https://gamebanana.com/",
            LauncherExeNames = ["XXMI Launcher.exe", "NTELauncher.exe"],
            ImporterExeNames = ["XXMI Launcher.exe", "3DMigoto Loader.exe"]
        },
        ["Promilia"] = new()
        {
            GameId = "Promilia",
            CoreName = "Promilia",
            DisplayName = "蓝色星原：旅谣",
            LauncherFolderLabel = "APMI 启动器目录",
            LauncherFolderHint = "例如：D:\\mod\\XXMI Launcher（APMI 独立版也可）",
            LauncherFolderPlaceholder = "选择包含 XXMI Launcher.exe 的文件夹",
            ModsFolderLabel = "APMI Mod 目录",
            ImporterName = "Azur Promilia Model Importer",
            ImporterShortName = "APMI",
            ImporterUrl = "https://gamebanana.com/wips/105597",
            LauncherExeNames = ["XXMI Launcher.exe", "launcher.exe"],
            ImporterExeNames = ["XXMI Launcher.exe", "3DMigoto Loader.exe"]
        }
    };

    /// <summary>内部枚举名（Genshin / Honkai …）到外壳 GameId（GI / HSR …）的映射</summary>
    public static string ToGameId(SupportedGames core) => GameCatalog.ByCore(core)?.Id ?? core.ToString();

    public static string ToGameId(string? coreName) =>
        Enum.TryParse<SupportedGames>(coreName, true, out var core) ? ToGameId(core) : coreName ?? string.Empty;

    public static string ToCoreName(string? gameId) => For(gameId).CoreName;

    public static GameConfigSchema For(string? gameId)
    {
        if (!string.IsNullOrWhiteSpace(gameId) && ById.TryGetValue(gameId, out var schema))
            return schema;

        return ById[GameCatalog.Fallback.Id];
    }
}
