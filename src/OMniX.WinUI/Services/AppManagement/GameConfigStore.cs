using System.Text.Json;
using OMniX.WinUI.Models.Settings;

namespace OMniX.WinUI.Services.AppManagement;

/// <summary>
///     游戏配置档案仓库：一个游戏一个 JSON 文件，放在 %LOCALAPPDATA%\OMniX\config\games\。
///     只负责文件读写，不碰旧的设置服务；旧档案的兼容迁移由 StartupViewModel 负责。
/// </summary>
public sealed class GameConfigStore
{
    private readonly string _root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OMniX", "config", "games");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public string GetConfigPath(string gameId) => Path.Combine(_root, gameId + ".json");

    public async Task<GameConfig?> LoadAsync(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            return null;

        var path = GetConfigPath(gameId);
        if (!File.Exists(path))
            return null;

        try
        {
            var config = JsonSerializer.Deserialize<GameConfig>(await File.ReadAllTextAsync(path), JsonOptions);
            if (config is not null)
                config.GameId = gameId;
            return config;
        }
        catch (Exception)
        {
            // 档案坏了就当没配过，别把配置页带崩；用户重新保存一次即可覆盖
            return null;
        }
    }

    public async Task SaveAsync(GameConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.GameId))
            throw new ArgumentException("GameId is required", nameof(config));

        Directory.CreateDirectory(_root);
        config.SchemaVersion = GameConfig.CurrentSchemaVersion;

        var temp = GetConfigPath(config.GameId) + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(config, JsonOptions));
        File.Move(temp, GetConfigPath(config.GameId), overwrite: true);
    }
}
