using Newtonsoft.Json;

namespace OMniX.WinUI.Models.Settings;

/// <summary>
///     一个游戏自己的配置档案。落盘位置：%LOCALAPPDATA%\OMniX\config\games\{GameId}.json。
///     与旧的 ModManagerOptions 不同，这里每个游戏一份，互不干扰；旧档案在首次读取时迁移过来。
/// </summary>
public sealed class GameConfig
{
    [JsonIgnore] public const string CurrentSchemaVersion = "1";

    public string GameId { get; set; } = string.Empty;
    public string SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>启动器 / XXMI 根目录（旧档案里的 GimiRootFolderPath）</summary>
    public string LauncherFolderPath { get; set; } = string.Empty;

    /// <summary>该游戏的 Mods 目录（旧档案里的 ModsFolderPath）</summary>
    public string ModsFolderPath { get; set; } = string.Empty;

    /// <summary>配置表单展示用的导入器信息，跟着游戏 Schema 写入，避免以后改游戏元数据时读不懂旧档案</summary>
    public string ImporterName { get; set; } = string.Empty;
    public string ImporterShortName { get; set; } = string.Empty;
    public string ImporterUrl { get; set; } = string.Empty;
    public string[] LauncherExeNames { get; set; } = [];
    public string[] ImporterExeNames { get; set; } = [];

    /// <summary>后置选项：保存时是否重新整理 Mods / 同时禁用全部 Mods</summary>
    public bool ReorganizeModsOnStartup { get; set; } = true;
    public bool DisableMods { get; set; }

    [JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(LauncherFolderPath) &&
                                !string.IsNullOrWhiteSpace(ModsFolderPath);
}
