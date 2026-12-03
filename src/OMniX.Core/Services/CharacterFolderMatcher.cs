using OMniX.Core.GamesService;
using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.Helpers;

namespace OMniX.Core.Services;

/// <summary>
///     文件夹名和角色之间的匹配强度，数值越大越确定。
/// </summary>
public enum CharacterFolderMatchKind
{
    None = 0,

    /// <summary>拼写相近（错字、少字），只用来提示，不拿它搬目录</summary>
    Fuzzy = 1,

    /// <summary>角色名出现在文件夹名中间</summary>
    Contains = 2,

    /// <summary>角色名是文件夹名的开头或结尾（「汤汤-泳装」「Tangtang_Bikini」）</summary>
    Affix = 3,

    /// <summary>归一化后完全相等</summary>
    Exact = 4
}

/// <summary>
///     一次匹配的结果。Ambiguous=true 表示有多个角色同样匹配，调用方必须放弃自动整理。
/// </summary>
public readonly record struct CharacterFolderMatch(
    IModdableObject? Character,
    CharacterFolderMatchKind Kind,
    string MatchedText,
    bool Ambiguous)
{
    public static CharacterFolderMatch None => new(null, CharacterFolderMatchKind.None, string.Empty, false);

    public bool HasCandidate => Character is not null;

    /// <summary>完全相等 / 前后缀：可以放心整理到该角色目录。</summary>
    public bool IsConfident =>
        HasCandidate && !Ambiguous && Kind >= CharacterFolderMatchKind.Affix;

    /// <summary>再加上「包含」：可以认为 Mod 属于这个角色，但只在不会误伤的前提下使用。</summary>
    public bool IsUsable =>
        HasCandidate && !Ambiguous && Kind >= CharacterFolderMatchKind.Contains;
}

/// <summary>
///     统一的对角色识别入口。刷新整理、Mod 重排都用这一份，避免两处规则不一致。
///
///     识别依据（按顺序）：
///      1. 每款游戏自己的别名（女主 / 荧 / 开拓者 …）
///      2. characters.json 里的 InternalName、ModFilesName、DisplayName
///      3. characters.json 里的 Keys（这是以前完全没用上的一份别名数据）
///
///     归一化统一走 ModFolderHelpers.NormalizeName：全角转半角、去掉空格标点、转小写。
///     多个角色同样匹配时返回 Ambiguous，绝不猜。
/// </summary>
public static class CharacterFolderMatcher
{
    /// <summary>
    ///     分类目录名。这些名字属于分类，不是角色，哪怕 characters.json 里真有一条同名占位角色
    ///     （鸣潮的大世界 / 武器 / 滑翔翼，终末地和异环的 NPC / UI / Weapons）也不能当成角色目录来搬。
    /// </summary>
    private static readonly string[] ReservedFolderNames =
    [
        "角色", "npc", "大世界", "武器", "滑翔翼", "其他", "others", "ui", "载具", "功能", "物件"
    ];

    /// <summary>
    ///     经验映射：玩家习惯叫法和安装包里 InternalName 对不上的情况。
    ///     只放能确定的一对一关系；主角这种男女两条数据的，按性别分开写，不做合并猜测。
    ///     这些是社区通行叫法，不是官方数据，扩充时请自行核对。
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, string>> GameAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["WuWa"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["漂泊者"] = "Rover",
                ["女主"] = "Rover",
                ["男主"] = "Rover",
                ["主角"] = "Rover",
                ["珂莱塔"] = "Carlotta",
                ["希格莉卡"] = "Sigrika"
            },
            ["GI"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["荧"] = "Traveler (Female)",
                ["空"] = "Traveler (Male)",
                ["女主"] = "Traveler (Female)",
                ["男主"] = "Traveler (Male)"
            },
            ["HSR"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["开拓者"] = "Trailblazer",
                ["主角"] = "Trailblazer",
                ["星"] = "Trailblazer",
                ["穹"] = "Trailblazer"
            },
            ["ZZZ"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["铃"] = "Belle",
                ["哲"] = "Wise"
            },
            ["Endfield"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["男主"] = "EndministratorMale",
                ["女主"] = "EndministratorFemale",
                ["管理员"] = "EndministratorMale"
            }
        };

    /// <summary>匹配单个文件夹名。返回的 Character 为 null 时，看 Ambiguous 判断是「没认出来」还是「认出了不止一个」。</summary>
    public static CharacterFolderMatch Match(string? folderName, IEnumerable<IModdableObject> characters,
        IEnumerable<ICategory>? categories = null)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            return CharacterFolderMatch.None;

        var folder = Normalize(folderName);

        if (folder.Length == 0)
            return CharacterFolderMatch.None;

        var reserved = BuildReservedNames(categories);

        var candidates = characters
            .Where(character => character is not null && !IsReservedBucket(character, reserved))
            .ToList();

        if (candidates.Count == 0)
            return CharacterFolderMatch.None;

        var alias = MatchAlias(folder, candidates);

        if (alias is not null)
            return new CharacterFolderMatch(alias, CharacterFolderMatchKind.Exact, alias.DisplayName, false);

        var scored = new List<(IModdableObject Character, CharacterFolderMatchKind Kind, int Score, string Text)>();

        foreach (var character in candidates)
        {
            var best = (Kind: CharacterFolderMatchKind.None, Score: 0, Text: string.Empty);

            foreach (var name in EnumerateNames(character))
            {
                var result = Score(folder, name);

                if (result.Score > best.Score)
                    best = result;
            }

            if (best.Score > 0)
                scored.Add((character, best.Kind, best.Score, best.Text));
        }

        if (scored.Count == 0)
            return CharacterFolderMatch.None;

        var topScore = scored.Max(item => item.Score);
        var top = scored.Where(item => item.Score == topScore).ToList();

        // 两个角色打平就放弃。宁可留在原地等玩家判断，也不要搬错。
        // 另外：只要不是完全相等，而且还有第二个角色也能沾上边（比如「阿贝多-白术」这种双人 Mod），
        // 同样算歧义。前后缀的分数再高也不能盖过「这文件夹里可能有两个角色」这件事。
        if (top.Count > 1 || (scored.Count > 1 && top[0].Kind != CharacterFolderMatchKind.Exact))
            return new CharacterFolderMatch(null, top[0].Kind, top[0].Text, true);

        return new CharacterFolderMatch(top[0].Character, top[0].Kind, top[0].Text, false);
    }

    private static IEnumerable<string> EnumerateNames(IModdableObject character)
    {
        if (!string.IsNullOrWhiteSpace(character.InternalName.ToString()))
            yield return character.InternalName.ToString();

        if (!string.IsNullOrWhiteSpace(character.ModFilesName))
            yield return character.ModFilesName;

        if (!string.IsNullOrWhiteSpace(character.DisplayName))
            yield return character.DisplayName;

        if (character is ICharacter withKeys)
        {
            foreach (var key in withKeys.Keys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    yield return key;
            }
        }
    }

    private static (CharacterFolderMatchKind Kind, int Score, string Text) Score(string folder, string candidate)
    {
        var name = Normalize(candidate);

        if (name.Length == 0)
            return (CharacterFolderMatchKind.None, 0, string.Empty);

        if (string.Equals(folder, name, StringComparison.Ordinal))
            return (CharacterFolderMatchKind.Exact, 1000 + name.Length, candidate);

        // 英文名太短（an / lu / iya）做包含和相似度判断会大面积误伤（「Jiyan_Bikini」里就含 iya），
// 所以英文的门槛要单独抬高；中文两个字已经足够有辨识度。
        var ascii = IsAscii(name);
        var affixMin = ascii ? 3 : 2;
        var containsMin = ascii ? 4 : 3;
        var reverseMin = ascii ? 4 : 2;
        var fuzzyMin = ascii ? 5 : 3;

        if (name.Length >= affixMin)
        {
            if (folder.StartsWith(name, StringComparison.Ordinal) ||
                folder.EndsWith(name, StringComparison.Ordinal))
                return (CharacterFolderMatchKind.Affix, 700 + name.Length, candidate);

            if (name.Length >= containsMin && folder.Contains(name, StringComparison.Ordinal))
                return (CharacterFolderMatchKind.Contains, 500 + name.Length, candidate);

            // 反向包含：文件夹里只写了角色名的一部分（「绫华」对「神里绫华」、「卡提」对「卡提希娅」）。
            // 玩家这么命名很常见，正着匹配不上就白搬进大世界了。
            if (folder.Length >= reverseMin && name.Contains(folder, StringComparison.Ordinal))
                return (CharacterFolderMatchKind.Affix, 650 + folder.Length, candidate);
        }

        if (name.Length >= fuzzyMin && folder.Length >= fuzzyMin)
        {
            var similarity = Similarity(folder, name);

            if (similarity >= 0.8)
                return (CharacterFolderMatchKind.Fuzzy, 200 + (int)(similarity * 100), candidate);
        }

        return (CharacterFolderMatchKind.None, 0, string.Empty);
    }

    private static IModdableObject? MatchAlias(string folder, IReadOnlyList<IModdableObject> candidates)
    {
        foreach (var game in GameAliases)
        {
            string? target = null;

            foreach (var pair in game.Value)
            {
                if (string.Equals(Normalize(pair.Key), folder, StringComparison.Ordinal))
                {
                    target = pair.Value;
                    break;
                }
            }

            if (target is null)
                continue;

            var targetName = Normalize(target);

            foreach (var candidate in candidates)
            {
                // 角色库是全局的，别名必须限定在同一款游戏里，否则「铃」会串到别的游戏
                if (candidate is ICharacter character &&
                    !string.IsNullOrWhiteSpace(character.GameId) &&
                    !string.Equals(character.GameId, game.Key, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (string.Equals(Normalize(candidate.InternalName.ToString()), targetName,
                        StringComparison.Ordinal))
                    return candidate;
            }
        }

        return null;
    }

    private static HashSet<string> BuildReservedNames(IEnumerable<ICategory>? categories)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in ReservedFolderNames)
            reserved.Add(Normalize(name));

        if (categories is null)
            return reserved;

        foreach (var category in categories)
        {
            foreach (var name in ModFolderHelpers.GetCategoryFolderNameCandidates(
                         category.InternalName.ToString()))
                reserved.Add(Normalize(name));
        }

        return reserved;
    }

    private static bool IsReservedBucket(IModdableObject character, ISet<string> reserved)
    {
        string?[] names = [character.InternalName.ToString(), character.DisplayName, character.ModFilesName];

        foreach (var name in names)
        {
            var normalized = Normalize(name);

            if (normalized.Length > 0 && reserved.Contains(normalized))
                return true;
        }

        return false;
    }

    /// <summary>去掉 DISABLED_ 前缀 + 全角转半角 + 只留字母数字 + 转小写。</summary>
    public static string Normalize(string? value) =>
        ModFolderHelpers.NormalizeName(ModFolderHelpers.GetFolderNameWithoutDisabledPrefix(value ?? string.Empty));

    private static bool IsAscii(string value)
    {
        foreach (var c in value)
        {
            if (c > 127)
                return false;
        }

        return true;
    }

    /// <summary>编辑距离相似度，只用于「会不会其实是这个角色」的提示级别判断。</summary>
    private static double Similarity(string first, string second)
    {
        if (first.Length == 0 || second.Length == 0)
            return 0;

        var a = first.Length > 48 ? first[..48] : first;
        var b = second.Length > 48 ? second[..48] : second;

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;

            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;

                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return 1.0 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }
}