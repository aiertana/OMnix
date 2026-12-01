using Microsoft.UI.Xaml.Data;

namespace OMniX.WinUI.Helpers.Xaml;

/// <summary>
///     二开：设置页游戏下拉 / 游戏说明用。
///     内部值是 SupportedGames 的英文枚举名（WuWa / Genshin / Neverness …），
///     界面上一律换成中文；ConverterParameter=description 时输出当前游戏的中文说明。
/// </summary>
public class GameDisplayNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var coreName = value?.ToString();
        var displayName = GameCatalog.DisplayName(coreName);

        if (parameter is string mode && mode.Equals("description", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(displayName))
                return "每款游戏的设置分开保存，切换游戏后会重新启动应用。";

            return $"当前游戏：{displayName}。每款游戏的设置分开保存，切换游戏后会重新启动应用。";
        }

        return displayName;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
