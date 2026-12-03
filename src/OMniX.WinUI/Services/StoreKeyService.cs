using System;
using System.IO;

namespace OMniX.WinUI.Services;

/// <summary>
///     二开：GameBanana 在线商店的「密钥激活」壳。
///
///     这是个纯展示层的开关，不碰商店本身的任何代码：没激活时侧栏那个位置
///     显示普通「Mod 安装」页、功能专区不摆商城卡、任何通往商店的导航都被
///     NavigationService 拦下来；独立的「OMniX商城密钥.exe」写下一个标记后，
///     侧栏才变成 GameBanana、商城卡才显示出来。
///
///     标记放 %LOCALAPPDATA%\OMniX 下，跟插件/缓存同一个数据根：
///     密钥 exe 不管放在哪个文件夹都能写到同一个位置，管理器也不管从哪个
///     目录启动都读得到（复制一份到桌面给别人的场景也能用）。
///
///     ⚠️ 文件名和签名必须和 src/StoreKey/StoreKey.cs 保持一致，改一处要改两处。
/// </summary>
public static class StoreKeyService
{
    public const string Signature = "OMNiX-GB-STORE-UNLOCK-v1";
    public const string FileName = "store.lic";

    /// <summary>激活标记的完整路径。</summary>
    public static string LicensePath => Path.Combine(LicenseFolder, FileName);

    /// <summary>标记所在目录（跟商店缓存同目录，隐蔽一点）。</summary>
    public static string LicenseFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OMniX", "GameBananaStore");

    /// <summary>
    ///     当前是否已激活。故意每次都读盘、不缓存：用户点完密钥 exe 切回窗口
    ///     就能立刻看到侧栏变化，不用重启管理器。
    /// </summary>
    public static bool IsUnlocked
    {
        get
        {
            try
            {
                var path = LicensePath;
                if (!File.Exists(path))
                    return false;

                var content = File.ReadAllText(path);
                return content.StartsWith(Signature, StringComparison.Ordinal);
            }
            catch (Exception)
            {
                // 读不了就当没激活，别因为一个坏文件把管理器带崩
                return false;
            }
        }
    }
}
