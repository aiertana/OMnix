using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.Helpers;

namespace OMniX.Core.GamesService.Models;

public class Category : ICategory
{
    public string DisplayName { get; set; }
    public string DisplayNamePlural { get; set; }
    public InternalName InternalName { get; init; }
    public ModCategory ModCategory { get; init; }
    public Type ModdableObjectType { get; }


    private Category(InternalName internalName, ModCategory modCategory, string displayName, string displayNamePlural,
        Type moddableObjectType)
    {
        ModCategory = modCategory;
        DisplayName = displayName;
        DisplayNamePlural = displayNamePlural;
        ModdableObjectType = moddableObjectType;
        InternalName = internalName;
    }


    public bool Equals(ICategory? other)
    {
        if (ReferenceEquals(null, other)) return false;
        if (ReferenceEquals(this, other)) return true;
        return InternalName.Equals(other.InternalName);
    }

    public bool Equals(INameable? other)
    {
        if (ReferenceEquals(null, other)) return false;
        if (ReferenceEquals(this, other)) return true;
        return InternalName.Equals(other.InternalName);
    }

    public static ICategory CreateForCharacter()
    {
        var internalName = new InternalName("Character");

        return new Category(internalName, ModCategory.Character, "角色", "角色列表", typeof(ICharacter));
    }

    internal static ICategory CreateForNpc()
    {
        var internalName = new InternalName("NPC");

        return new Category(internalName, ModCategory.NPC, "NPC", "NPC", typeof(INpc));
    }

    internal static ICategory CreateForObjects()
    {
        var internalName = new InternalName("Object");

        return new Category(internalName, ModCategory.Object, "物件", "物件", typeof(IGameObject));
    }

    internal static ICategory CreateForWeapons()
    {
        var internalName = new InternalName("Weapon");

        return new Category(internalName, ModCategory.Weapons, "武器", "武器", typeof(IWeapon));
    }

    /// <summary>
    ///     二开：侧栏把「物件列表 / 武器列表」合并成一个「大世界」入口用的虚拟分类。
    ///     它只用于导航和列表展示，不写进 Mod 目录、也不进 GetCategories()，
    ///     每个条目自己的 ModCategory 仍然是 Object / Weapons。
    /// </summary>
    public static ICategory CreateForOpenWorld()
    {
        var internalName = new InternalName("OpenWorld");

        return new Category(internalName, ModCategory.Object, "大世界", "大世界", typeof(IModdableObject));
    }

    internal static ICategory CreateDefaultCustom()
    {
        var internalName = new InternalName("Custom");

        return new Category(internalName, ModCategory.Custom, "自定义", "自定义", typeof(IModdableObject));
    }

    internal static ICategory[] GetAllPredefinedCategories()
    {
        return new ICategory[]
        {
            CreateForCharacter(),
            CreateForNpc(),
            CreateForObjects(),
            CreateForWeapons()
        };
    }

    internal static ICategory CreateCustom(string internalNameString, string displayName, string displayNamePlural)
    {
        var internalName = new InternalName(internalNameString);
        displayName = displayName.IsNullOrEmpty() ? internalNameString : displayName;
        displayNamePlural = displayNamePlural.IsNullOrEmpty() ? displayName : displayNamePlural;

        var categories = Enum.GetValues<ModCategory>().Select(categoryEnum => categoryEnum.ToString().ToLower());

        if (categories.Contains(internalName.Id))
            throw new ArgumentException($"The internal name '{internalName}' is already used internally in OMniX");


        return new Category(internalName, ModCategory.Custom, displayName, displayNamePlural,
            typeof(IModdableObject));
    }
}