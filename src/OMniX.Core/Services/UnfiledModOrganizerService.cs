using OMniX.Core.Contracts.Entities;
using OMniX.Core.Contracts.Services;
using OMniX.Core.GamesService;
using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.Helpers;
using Serilog;

namespace OMniX.Core.Services;

/// <summary>
///     Timbre「Health / 未归档 Mod」那套交互的 OMniX 版：
///    扫 Mods 根目录下不属于任何角色的文件夹，让用户选一个角色批量归档。
///    只处理文件夹级 Mod（和 OMniX 现有的角色 Mod 列表粒度一致），不碰已归档角色目录里的东西。
/// </summary>
public sealed class UnfiledModOrganizerService
{
    public sealed record UnfiledModItem(string Id, string Name, string FullPath, string SizeText,
        string? SuggestedCharacter)
    {
        public bool IsSelected { get; set; } = true;
    }

    public sealed record MoveResult(int MovedCount, IReadOnlyList<string> Errors);

    private static readonly HashSet<string> ModFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ini", ".buf", ".dds", ".ib", ".vb", ".dds", ".png", ".jpg", ".webp"
    };

    private readonly ISkinManagerService _skinManagerService;
    private readonly ModCrawlerService _modCrawlerService;
    private readonly IGameService _gameService;
    private readonly ILogger _logger = Log.ForContext<UnfiledModOrganizerService>();

    public UnfiledModOrganizerService(ISkinManagerService skinManagerService,
        ModCrawlerService modCrawlerService, IGameService gameService)
    {
        _skinManagerService = skinManagerService;
        _modCrawlerService = modCrawlerService;
        _gameService = gameService;
    }

    public IReadOnlyList<UnfiledModItem> Scan()
    {
        var result = new List<UnfiledModItem>();
        if (!_skinManagerService.IsInitialized)
            return result;

        var modsRoot = _skinManagerService.ActiveModsFolderPath;
        if (string.IsNullOrWhiteSpace(modsRoot) || !Directory.Exists(modsRoot))
            return result;

        var knownFolders = _skinManagerService.CharacterModLists
            .Select(x => NormalizePath(x.AbsModsFolderPath))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var directory in SafeEnumerateDirectories(modsRoot))
        {
            var normalized = NormalizePath(directory.FullName);
            if (knownFolders.Contains(normalized))
                continue;

            // 角色目录（角色\xxx）由 LegacyCharacterOrganizer 管，这里只收根目录散落的 Mod
            if (directory.Name.Equals("角色", StringComparison.OrdinalIgnoreCase) ||
                directory.Name.Equals("character", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!LooksLikeModFolder(directory.FullName))
                continue;

            var suggestion = GuessCharacter(directory.FullName, directory.Name);
            result.Add(new UnfiledModItem(
                directory.FullName,
                directory.Name,
                directory.FullName,
                FormatSize(GetFolderSize(directory.FullName)),
                suggestion));
        }

        return result.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<MoveResult> MoveAsync(IReadOnlyList<string> ids, string targetInternalName)
    {
        var errors = new List<string>();
        if (ids.Count == 0)
            return new MoveResult(0, errors);

        if (string.IsNullOrWhiteSpace(targetInternalName))
            return new MoveResult(0, ["请先选择目标角色"]);

        ICharacterModList? targetList = null;
        try
        {
            targetList = _skinManagerService.GetCharacterModList(targetInternalName);
        }
        catch (Exception ex)
        {
            errors.Add($"找不到角色 Mod 目录：{ex.Message}");
            return new MoveResult(0, errors);
        }

        var targetFolder = targetList.AbsModsFolderPath;
        try
        {
            Directory.CreateDirectory(targetFolder);
        }
        catch (Exception ex)
        {
            errors.Add($"无法创建目标目录：{ex.Message}");
            return new MoveResult(0, errors);
        }

        var moved = 0;
        foreach (var source in ids)
        {
            try
            {
                if (!Directory.Exists(source))
                {
                    errors.Add($"目录不存在：{source}");
                    continue;
                }

                if (IsSameOrInside(source, targetFolder))
                    continue;

                var destination = UniqueDestination(targetFolder, Path.GetFileName(source.TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!);
                MoveDirectory(source, destination);
                moved++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(source)}：{ex.Message}");
            }
        }

        if (moved > 0)
            await _skinManagerService.RefreshModsAsync(targetInternalName).ConfigureAwait(false);

        return new MoveResult(moved, errors);
    }

    private string? GuessCharacter(string folderPath, string folderName)
    {
        try
        {
            var matched = _modCrawlerService.GetMatchingModdableObjects(folderPath).FirstOrDefault();
            if (matched is not null)
                return matched.DisplayName;
        }
        catch (Exception ex)
        {
            _logger.Verbose(ex, "按 Mod 文件内容猜角色失败：{Folder}", folderPath);
        }

        var normalized = ModFolderHelpers.NormalizeName(folderName);
        var byName = _gameService.GetAllModdableObjects()
            .FirstOrDefault(x => string.Equals(ModFolderHelpers.NormalizeName(x.DisplayName), normalized,
                StringComparison.OrdinalIgnoreCase));
        return byName?.DisplayName;
    }

    private static bool LooksLikeModFolder(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Take(500))
            {
                if (ModFileExtensions.Contains(Path.GetExtension(file)))
                    return true;
            }
        }
        catch (Exception)
        {
            // 读不到就保守当成不是 Mod，避免误搬用户文件夹
        }

        return false;
    }

    private static long GetFolderSize(string path)
    {
        long size = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                size += new FileInfo(file).Length;
        }
        catch (Exception)
        {
            //  size 只用来展示，读不全就算个大概
        }

        return size;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):F1} GB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        >= 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B"
    };

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return path;
        }
    }

    private static bool IsSameOrInside(string child, string parent)
    {
        var c = NormalizePath(child) + Path.DirectorySeparatorChar;
        var p = NormalizePath(parent);
        return c.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string UniqueDestination(string parent, string name)
    {
        var candidate = Path.Combine(parent, name);
        if (!Directory.Exists(candidate))
            return candidate;

        for (var i = 2; ; i++)
        {
            candidate = Path.Combine(parent, $"{name} ({i})");
            if (!Directory.Exists(candidate))
                return candidate;
        }
    }

    private static void MoveDirectory(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
            return;
        }
        catch (IOException)
        {
            // 跨卷等情况退化为复制 + 删除
        }

        CopyDirectory(source, destination);
        Directory.Delete(source, true);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);

        foreach (var directory in SafeEnumerateDirectories(source))
            CopyDirectory(directory.FullName, Path.Combine(destination, directory.Name));
    }

    private static IEnumerable<DirectoryInfo> SafeEnumerateDirectories(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories().ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }
}
