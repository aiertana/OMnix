using System.Text;
using OMniX.Core.GamesService;
using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.Helpers;

namespace OMniX.Core.Services;

/// <summary>
///     二开：角色分类目录整理。参考 QAQM 的「刷新角色列表 / 整理助手」。
///     只移动分类目录里的真实 Mod 文件夹，跳过同名，清理已经空掉的旧目录，不删除任何 Mod 内容。
/// </summary>
public sealed record LegacyCharacterMove(
    string CharacterDisplayName,
    string CharacterInternalName,
    string TargetCategoryName,
    string SourceFolderName,
    string SourceFolderPath,
    string ModName,
    string SourceModPath,
    string TargetModPath,
    bool TargetExists);

public sealed record LegacyCharacterScan(
    IReadOnlyList<LegacyCharacterMove> Moves,
    IReadOnlyList<string> SourceFolders,
    IReadOnlyList<string> TargetCharacters,
    IReadOnlyList<string> EmptyFolders)
{
    public bool HasCandidates => Moves.Count > 0;

    public int ModCount => Moves.Count;

    public int FolderCount => SourceFolders.Count;

    /// <summary>
    ///     看出来了像某个角色、但置信度不足（或者同时匹配多个角色）所以没动的目录。
    ///     不参与整理，只在日志/界面上提示，避免「明明是我的角色 Mod，却被搬进大世界」。
    /// </summary>
    public IReadOnlyList<string> UnmatchedFolders { get; init; } = [];
}

public sealed record LegacyCharacterMigrateResult(
    int MovedMods,
    IReadOnlyList<string> SkippedConflicts,
    IReadOnlyList<string> RemovedEmptyFolders,
    IReadOnlyList<string> Errors);

/// <summary>
///     刷新时的目录整理。所有角色识别都走 <see cref="CharacterFolderMatcher"/>，
///     和 Mod 列表用的是同一套规则（InternalName / ModFilesName / DisplayName / Keys / 游戏别名）。
///
///     和旧版的行为差异（都是为了避免误搬）：
///      1. 置信度不足（拼写相近、或者同时匹配多个角色）的目录原地不动，只记进 UnmatchedFolders；
///      2. 根目录下一个自身就带 .ini 的文件夹按「单个 Mod」处理，不再把它的贴图子目录当 Mod 拆开搬；
///      3. 认不出的散装 Mod 归到 Others 角色自己的目录（「其他角色」），不再写死一个没人认的 others；
///      4. 分类目录名（角色 / 大世界 / 武器 / NPC / UI …）永远不当角色目录搬，哪怕 characters.json 里
///         真的存在同名的占位角色（鸣潮的大世界/武器/滑翔翼、终末地和异环的 NPC/UI/Weapons）。
/// </summary>
public static class LegacyCharacterOrganizer
{
    /// <summary>
    ///     扫描分类目录下名字不规范的旧角色目录（中文名、大小写不一致、旧管理器结构等）。
    /// </summary>
    /// <param name="relocateUnmatched">
    ///     true：根目录下完全认不出来的 Mod 归到「大世界」；false：只报告，不搬。
    /// </param>
    public static LegacyCharacterScan Scan(string modsPath, IEnumerable<ICategory> categories,
        IEnumerable<IModdableObject> characters, bool relocateUnmatched = true)
    {
        var moves = new List<LegacyCharacterMove>();
        var sourceFolders = new List<string>();
        var targets = new List<string>();
        var emptyFolders = new List<string>();
        var unmatched = new List<string>();

        if (string.IsNullOrWhiteSpace(modsPath) || !Directory.Exists(modsPath))
            return new LegacyCharacterScan(moves, sourceFolders, targets, emptyFolders)
            {
                UnmatchedFolders = unmatched
            };

        var categoryList = categories.ToList();
        var allCharacters = characters.Where(character => character is not null).ToList();

        // 分类目录本身（角色 / NPC / 武器 / 大世界…）不参与「根目录角色文件夹」的整理。
        // 用户可能有和分类同名的自定义角色，不排除的话整个分类目录会被当成角色目录搬走。
        var categoryFolderNames = categoryList
            .SelectMany(category => ModFolderHelpers
                .GetCategoryFolderNameCandidates(category.InternalName.ToString()))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var others = allCharacters.FirstOrDefault(character =>
            character.InternalName.Equals("Others"));

        var othersRelativePath = others is null ? "其他" : GetTargetRelativePath(others);

        var worldFolderName = ModFolderHelpers.GetCategoryFolderName("object");

        // 已经处理或已经报告过的根目录。C 段只看剩下的，避免把「疑似角色」再搬进大世界。
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A. Mods 根目录下的角色目录（QAQM 旧结构：Mods\尤诺\xxx，或者直接 Mods\Tangtang_Bikini）
        foreach (var folder in SafeEnumerateDirectories(modsPath))
        {
            if (categoryFolderNames.Contains(folder.Name))
                continue;

            var match = CharacterFolderMatcher.Match(folder.Name, allCharacters, categoryList);

            if (match.Character is null)
            {
                if (match.Ambiguous)
                {
                    handled.Add(folder.FullName);
                    unmatched.Add($"{folder.Name}（同时匹配多个角色，已跳过）");
                }

                continue;
            }

            handled.Add(folder.FullName);

            if (!match.IsConfident)
            {
                unmatched.Add($"{folder.Name} → 疑似「{match.Character.DisplayName}」，置信度不足已跳过");
                continue;
            }

            var character = match.Character;
            var categoryName = character.ModCategory?.InternalName.ToString();

            if (string.IsNullOrWhiteSpace(categoryName))
                continue;

            var canonicalDir = Path.Combine(modsPath, GetTargetRelativePath(character));

            // 已经在规范位置就跳过。
            // 这里不能只比文件夹名 —— Mods\心 和 角色\心 名字一样但位置不同。
            if (string.Equals(folder.FullName, canonicalDir, StringComparison.OrdinalIgnoreCase))
                continue;

            // 根目录下一个自带 .ini 的文件夹：它本身就是一个 Mod，不是「角色目录」。
            // 按角色目录处理会把里面的贴图子目录当成 Mod 一个个搬走。
            if (HasModFilesInRoot(folder))
            {
                var singleTarget = Path.Combine(canonicalDir, folder.Name);

                sourceFolders.Add(folder.FullName);

                if (!targets.Contains(character.DisplayName))
                    targets.Add(character.DisplayName);

                moves.Add(new LegacyCharacterMove(
                    character.DisplayName,
                    character.InternalName.ToString(),
                    Path.GetFileName(canonicalDir),
                    folder.Name,
                    folder.Parent?.FullName ?? modsPath,
                    folder.Name,
                    folder.FullName,
                    singleTarget,
                    Directory.Exists(singleTarget)));

                continue;
            }

            var rootModFolders = SafeEnumerateDirectories(folder.FullName);

            if (rootModFolders.Count == 0)
            {
                emptyFolders.Add(folder.FullName);
                continue;
            }

            sourceFolders.Add(folder.FullName);

            if (!targets.Contains(character.DisplayName))
                targets.Add(character.DisplayName);

            foreach (var modFolder in rootModFolders)
            {
                var targetPath = Path.Combine(canonicalDir, modFolder.Name);

                moves.Add(new LegacyCharacterMove(
                    character.DisplayName,
                    character.InternalName.ToString(),
                    Path.GetFileName(canonicalDir),
                    folder.Name,
                    folder.FullName,
                    modFolder.Name,
                    modFolder.FullName,
                    targetPath,
                    Directory.Exists(targetPath)));
            }
        }

        // B. 分类目录下的旧角色目录（Mods\角色\尤诺、Mods\weapon\xxx 之类）
        foreach (var category in categoryList)
        {
            var categoryInternalName = category.InternalName.ToString();

            // 旧的英文分类目录（character）也要扫，里面的残留 Mod 要搬到中文目录去
            var categoryPaths = ModFolderHelpers.GetCategoryFolderNameCandidates(categoryInternalName)
                .Select(name => Path.Combine(modsPath, name))
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var categoryPath in categoryPaths)
            {
                foreach (var folder in SafeEnumerateDirectories(categoryPath))
                {
                    var match = CharacterFolderMatcher.Match(folder.Name, allCharacters, categoryList);

                    if (match.Character is null)
                    {
                        if (match.Ambiguous)
                            unmatched.Add($"{folder.Name}（同时匹配多个角色，已跳过）");

                        continue;
                    }

                    if (!match.IsConfident)
                    {
                        unmatched.Add($"{folder.Name} → 疑似「{match.Character.DisplayName}」，置信度不足已跳过");
                        continue;
                    }

                    var character = match.Character;

                    // 按对象自己的分类算目标（角色 → Mods\中文名，非角色 → Mods\分类\internalName），
                    // 不能用外层目录的分类，否则扫 武器\ 时会把内容当成角色搬走。
                    var canonicalParent = Path.Combine(modsPath, GetTargetRelativePath(character));

                    // 已经在规范位置，无需整理
                    if (string.Equals(folder.FullName, canonicalParent, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var modFolders = HasModFilesInRoot(folder)
                        ? new List<DirectoryInfo> { folder }
                        : SafeEnumerateDirectories(folder.FullName);

                    if (modFolders.Count == 0)
                    {
                        emptyFolders.Add(folder.FullName);
                        continue;
                    }

                    sourceFolders.Add(folder.FullName);

                    if (!targets.Contains(character.DisplayName))
                        targets.Add(character.DisplayName);

                    foreach (var modFolder in modFolders)
                    {
                        // 自带 .ini 的文件夹本身就是 Mod：目标放在角色目录下、保持原名
                        var isSelf = ReferenceEquals(modFolder, folder);
                        var targetPath = isSelf
                            ? Path.Combine(canonicalParent, folder.Name)
                            : Path.Combine(canonicalParent, modFolder.Name);

                        moves.Add(new LegacyCharacterMove(
                            character.DisplayName,
                            character.InternalName.ToString(),
                            Path.GetFileName(canonicalParent),
                            folder.Name,
                            folder.FullName,
                            modFolder.Name,
                            modFolder.FullName,
                            targetPath,
                            Directory.Exists(targetPath)));
                    }
                }
            }
        }

        // C. 根目录下完全认不出归属的东西归类。
        //    看着像 Mod（有 .ini）→ 归到大世界；不像 Mod（压缩包 / 散落文件）→ 归到 Others。
        foreach (var folder in SafeEnumerateDirectories(modsPath))
        {
            if (handled.Contains(folder.FullName))
                continue;

            if (categoryFolderNames.Contains(folder.Name))
                continue;

            var normalizedName = CharacterFolderMatcher.Normalize(folder.Name);

            // Others 自己的目录不挪
            if (string.Equals(normalizedName, CharacterFolderMatcher.Normalize("others"),
                    StringComparison.Ordinal) ||
                string.Equals(normalizedName, CharacterFolderMatcher.Normalize(othersRelativePath),
                    StringComparison.Ordinal))
                continue;

            var looksLikeMod = LooksLikeModFolder(folder);

            // 不像 Mod 的东西要归到 Others。但角色库里没有 Others 对象时（某些游戏确实没有），
            // 搬过去就是一个谁也读不到的目录，等于把用户的文件藏起来 —— 宁可留在原地并报告。
            if (!looksLikeMod && others is null)
            {
                unmatched.Add($"{folder.Name}（没有 Others 分类可归，未搬动）");
                continue;
            }

            if (!relocateUnmatched)
            {
                if (looksLikeMod)
                    unmatched.Add($"{folder.Name}（认不出归属，未搬动）");

                continue;
            }

            var targetParent = Path.Combine(modsPath, looksLikeMod ? worldFolderName : othersRelativePath);
            var targetPath = Path.Combine(targetParent, folder.Name);

            if (string.Equals(folder.FullName, targetPath, StringComparison.OrdinalIgnoreCase) ||
                Directory.Exists(targetPath))
                continue;

            if (looksLikeMod && !targets.Contains(worldFolderName))
                targets.Add(worldFolderName);

            sourceFolders.Add(folder.FullName);

            // 认不出又确实搬了，必须留痕：这类目录最可能是「新角色还没补中文名」，
            // 出现在大世界里就是用户说的「识别对不上」，日志里要能一眼看到。
            unmatched.Add($"{folder.Name}（认不出归属，已归入「{(looksLikeMod ? worldFolderName : othersRelativePath)}」）");

            moves.Add(new LegacyCharacterMove(
                looksLikeMod ? worldFolderName : othersRelativePath,
                folder.Name,
                Path.GetFileName(targetParent),
                folder.Name,
                folder.Parent?.FullName ?? modsPath,
                folder.Name,
                folder.FullName,
                targetPath,
                Directory.Exists(targetPath)));
        }

        return new LegacyCharacterScan(moves, sourceFolders, targets, emptyFolders)
        {
            UnmatchedFolders = unmatched
        };
    }

    /// <summary>
    ///     执行整理。跳过同名目标，移动完成后清理空掉的旧目录。
    /// </summary>
    public static LegacyCharacterMigrateResult Migrate(LegacyCharacterScan scan)
    {
        var moved = 0;
        var conflicts = new List<string>();
        var removed = new List<string>();
        var errors = new List<string>();

        foreach (var move in scan.Moves)
        {
            try
            {
                if (!Directory.Exists(move.SourceModPath))
                    continue;

                if (Directory.Exists(move.TargetModPath))
                {
                    // 不覆盖同名 Mod
                    conflicts.Add($"{move.CharacterDisplayName}/{move.ModName}");
                    continue;
                }

                var targetParent = Path.GetDirectoryName(move.TargetModPath);
                if (!string.IsNullOrEmpty(targetParent) && !Directory.Exists(targetParent))
                    Directory.CreateDirectory(targetParent);

                MoveDirectory(move.SourceModPath, move.TargetModPath);
                moved++;
            }
            catch (Exception e)
            {
                errors.Add($"{move.ModName}: {e.Message}");
            }
        }

        // 整理后把空掉的旧目录删掉（只删空目录，不会碰 Mod 内容）
        foreach (var sourceFolder in scan.SourceFolders)
        {
            try
            {
                if (!Directory.Exists(sourceFolder))
                    continue;

                if (Directory.EnumerateFileSystemEntries(sourceFolder).Any())
                    continue;

                Directory.Delete(sourceFolder);
                removed.Add(sourceFolder);
            }
            catch (Exception e)
            {
                errors.Add($"{sourceFolder}: {e.Message}");
            }
        }

        return new LegacyCharacterMigrateResult(moved, conflicts, removed, errors);
    }

    /// <summary>
    ///     「刷新并补充」：为缺失的角色创建规范分类目录。只建空文件夹，不动已有内容。
    /// </summary>
    public static int EnsureCharacterFolders(string modsPath, IEnumerable<ICategory> categories,
        IEnumerable<IModdableObject> characters)
    {
        if (string.IsNullOrWhiteSpace(modsPath))
            return 0;

        var categoryList = categories.ToList();

        var categoryNames = categoryList.Select(x => x.InternalName.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 分类目录名（角色 / 武器 / 滑翔翼…）。
        // 用户可能有和分类同名的自定义角色，补目录时不能把分类目录当成角色的老位置搬走。
        var categoryFolderNames = categoryList
            .SelectMany(category =>
                ModFolderHelpers.GetCategoryFolderNameCandidates(category.InternalName.ToString()))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var created = 0;

        foreach (var character in characters)
        {
            var categoryName = character.ModCategory?.InternalName.ToString();
            if (string.IsNullOrWhiteSpace(categoryName) || !categoryNames.Contains(categoryName))
                continue;

            // 角色 → Mods\中文名（不再套一层 角色\）；非角色 → Mods\分类\internalName
            var folderPath = Path.Combine(modsPath, GetTargetRelativePath(character));

            if (Directory.Exists(folderPath))
                continue;

            // 磁盘上可能已经有同一个角色的目录，只是写法不同
            // （多空格、全角半角、·/・、大小写）。以前会当成「这个角色没有目录」
            // 再建一个空的，于是同一个角色在磁盘上出现两个目录，Mod 还留在旧的那个里。
            // 这里认出这种目录就直接改成规范名。
            if (string.Equals(categoryName, "character", StringComparison.OrdinalIgnoreCase))
            {
                var sameNameFolder = FindSameNameFolder(modsPath, character, categoryFolderNames);

                if (sameNameFolder is not null)
                {
                    try
                    {
                        Directory.Move(sameNameFolder, folderPath);
                        created++;
                        continue;
                    }
                    catch
                    {
                        // 改不动就继续按老逻辑处理（搬旧位置或建空目录）
                    }
                }
            }

            // 老位置里有真实 Mod 就搬过来，别建一个空的把内容挡住
            var handled = false;

            foreach (var oldPath in GetLegacyPaths(modsPath, character, categoryFolderNames))
            {
                if (string.Equals(oldPath, folderPath, StringComparison.OrdinalIgnoreCase) ||
                    IsDirectoryEmpty(oldPath))
                    continue;

                try
                {
                    var parent = Path.GetDirectoryName(folderPath);

                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    Directory.Move(oldPath, folderPath);
                    created++;
                    handled = true;
                    break;
                }
                catch
                {
                    // 搬失败就退回到新建空目录
                }
            }

            if (handled)
                continue;

            try
            {
                Directory.CreateDirectory(folderPath);
                created++;
            }
            catch
            {
                // 单个角色建目录失败不影响其它角色
            }
        }

        // 清掉已经空掉的旧英文分类目录（character 之类），中文分类目录不动
        foreach (var category in categoryList)
        {
            var internalName = category.InternalName.ToString();
            var mappedName = ModFolderHelpers.GetCategoryFolderName(internalName);

            if (string.Equals(internalName, mappedName, StringComparison.OrdinalIgnoreCase))
                continue;

            var legacyPath = Path.Combine(modsPath, internalName);

            try
            {
                if (!Directory.Exists(legacyPath))
                    continue;

                if (!Directory.EnumerateFileSystemEntries(legacyPath).Any())
                    Directory.Delete(legacyPath, false);
            }
            catch
            {
                // 删不掉无所谓，下次整理还会处理
            }
        }

        return created;
    }

    /// <summary>
    ///     在 Mods 根目录下找「其实就是这个角色」的目录，
    ///     只是名字写法不同（空格、标点、全角半角、大小写）。
    /// </summary>
    private static string? FindSameNameFolder(string modsPath, IModdableObject moddableObject,
        ISet<string> categoryFolderNames)
    {
        var targets = EnumerateMatchNames(moddableObject)
            .Select(CharacterFolderMatcher.Normalize)
            .Where(target => !string.IsNullOrEmpty(target))
            .Distinct()
            .ToArray();

        if (targets.Length == 0)
            return null;

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(modsPath))
            {
                var name = Path.GetFileName(directory);

                // 分类目录（角色 / 武器 / 大世界…）不能当成角色目录
                if (categoryFolderNames.Contains(name))
                    continue;

                if (targets.Contains(CharacterFolderMatcher.Normalize(name)))
                    return directory;
            }
        }
        catch
        {
            // 目录读不到就当没找到
        }

        return null;
    }

    /// <summary>对象可能存在的旧目录位置，补全时按顺序找有内容的那个搬过来。</summary>
    private static IEnumerable<string> GetLegacyPaths(string modsPath, IModdableObject moddableObject,
        ISet<string> categoryFolderNames)
    {
        var internalName = moddableObject.InternalName.ToString();
        var displayName = ModFolderHelpers.SanitizeFolderName(moddableObject.DisplayName);
        var categoryName = moddableObject.ModCategory?.InternalName.ToString() ?? string.Empty;

        // Mods\{internalName}（更早的根目录老位置）。分类目录本身不能当角色目录搬。
        if (!categoryFolderNames.Contains(internalName))
            yield return Path.Combine(modsPath, internalName);

        if (!string.IsNullOrEmpty(displayName) && !categoryFolderNames.Contains(displayName))
            yield return Path.Combine(modsPath, displayName);

        // 上一版结构：Mods\角色\internalName
        foreach (var categoryFolder in ModFolderHelpers.GetCategoryFolderNameCandidates(categoryName))
        {
            yield return Path.Combine(modsPath, categoryFolder, internalName);

            if (!string.IsNullOrEmpty(displayName))
                yield return Path.Combine(modsPath, categoryFolder, displayName);
        }
    }

    /// <summary>参与比对的全部名字（内部名 / Mod 目录名 / 显示名 / Keys）。</summary>
    private static IEnumerable<string> EnumerateMatchNames(IModdableObject moddableObject)
    {
        yield return moddableObject.InternalName.ToString();

        if (!string.IsNullOrWhiteSpace(moddableObject.ModFilesName))
            yield return moddableObject.ModFilesName;

        if (!string.IsNullOrWhiteSpace(moddableObject.DisplayName))
            yield return moddableObject.DisplayName;

        if (moddableObject is ICharacter character)
        {
            foreach (var key in character.Keys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    yield return key;
            }
        }
    }

    /// <summary>
    ///     对象在 Mods 下的目标相对路径。
    ///     角色直接放根目录用中文名（Mods\漂泊者），非角色放分类目录（Mods\武器\internalName）。
    /// </summary>
    private static string GetTargetRelativePath(IModdableObject moddableObject)
    {
        var categoryName = moddableObject.ModCategory?.InternalName.ToString() ?? string.Empty;

        if (string.Equals(categoryName, "character", StringComparison.OrdinalIgnoreCase))
        {
            var displayName = ModFolderHelpers.SanitizeFolderName(moddableObject.DisplayName);

            return string.IsNullOrEmpty(displayName)
                ? moddableObject.InternalName.ToString()
                : displayName;
        }

        return Path.Combine(ModFolderHelpers.GetCategoryFolderName(categoryName),
            moddableObject.InternalName.ToString());
    }

    /// <summary>
    ///     文件夹自己（不是子目录）里有没有 .ini。
    ///     用来区分「角色目录」（里面装着若干个 Mod）和「Mod 目录」（自己就是 Mod）。
    /// </summary>
    private static bool HasModFilesInRoot(DirectoryInfo folder)
    {
        try
        {
            return folder.EnumerateFiles("*.ini").Any();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     看起来是不是一个 3DMigoto Mod 目录（本体或一层子目录里有 .ini）。
    ///     只看一层，避免在大目录上递归扫描拖慢整理。
    /// </summary>
    private static bool LooksLikeModFolder(DirectoryInfo folder)
    {
        try
        {
            if (folder.EnumerateFiles("*.ini").Any())
                return true;

            foreach (var subFolder in folder.EnumerateDirectories())
                if (subFolder.EnumerateFiles("*.ini").Any())
                    return true;
        }
        catch
        {
            // 读不了就当不是 Mod
        }

        return false;
    }

    /// <summary>目录不存在或者里面什么都没有都算「空」</summary>
    private static bool IsDirectoryEmpty(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return true;

        try
        {
            return !Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch
        {
            return true;
        }
    }

    private static List<DirectoryInfo> SafeEnumerateDirectories(string path)
    {
        try
        {
            return new DirectoryInfo(path)
                .EnumerateDirectories()
                .Where(x => !x.Name.StartsWith('.'))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static void MoveDirectory(string source, string target)
    {
        try
        {
            Directory.Move(source, target);
        }
        catch (IOException)
        {
            // 跨卷时 Directory.Move 会失败，退化成复制 + 删除
            CopyDirectory(source, target);
            Directory.Delete(source, true);
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);

        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);

        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    }
}