using System.Text.Json.Serialization;

namespace OMniX.Core.GamesService.Interfaces;

/// <summary>
/// In game playable character
/// </summary>
public interface ICharacter : IRarity, IDateSupport, IModdableObject, IEquatable<ICharacter>
{
    /// <summary>
    ///     角色归属游戏（GameCatalog Id：WuWa / GI / ZZZ / HSR / Endfield / Neverness）。
    ///     角色库是全局的，这个字段只负责标记归属，不决定能不能显示。
    /// </summary>
    public string GameId { get; internal set; }

    /// <summary>
    /// Unmodified version of the character.
    /// </summary>
    [Newtonsoft.Json.JsonIgnore]
    [JsonIgnore]
    public ICharacter DefaultCharacter { get; }

    public IGameClass Class { get; }
    public IGameElement Element { get; }
    public ICollection<string> Keys { get; internal set; }

    public ICollection<IRegion> Regions { get; }
    public ICollection<ICharacterSkin> Skins { get; }
}