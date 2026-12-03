using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OMniX.Core.Contracts.Services;
using OMniX.Core.GamesService;
using OMniX.WinUI.Contracts.ViewModels;
using OMniX.WinUI.Helpers;
using OMniX.WinUI.Services;
using OMniX.WinUI.Services.AppManagement;
using OMniX.WinUI.Services.Notifications;
using OMniX.WinUI.Services.Plugins;
using OMniX.WinUI.Views.Dialogs;
using Windows.UI;

namespace OMniX.WinUI.ViewModels;

/// <summary>
///     功能专区（原「插件专区」）。插件是独立于管理器的一份东西：
///     放在插件文件夹里，管理器只是扫一眼、显示出来，删掉插件文件管理器照常跑，
///     加载失败也只影响卡片本身，不会波及 Mod 管理和游戏启动。
/// </summary>
public partial class FeatureAreaViewModel : ObservableRecipient, INavigationAware
{
    /// <summary>「全局」头像的 Id：选它看所有插件（不分游戏），放全局通用的配置和插件。</summary>
    public const string GlobalId = "Global";
    // 两张开着用的插件卡统一用主色红（图标底色更淡一档），未上线的用更淡的灰。
    // 之前 Mod 加载那张是中性灰，和旁边 DLSS5 的红不一样，看着像没开，按你的要求统一了。
    private static readonly Color ActiveTint = Color.FromArgb(0x24, 0xE5, 0x48, 0x4D);    private static readonly Color ActiveText = Color.FromArgb(0xFF, 0xE5, 0x48, 0x4D);
    private static readonly Color MutedTint = Color.FromArgb(0x1A, 0x9A, 0xA0, 0xAE);
    private static readonly Color MutedText = Color.FromArgb(0xFF, 0x9A, 0xA0, 0xAE);

    /// <summary>
    ///     二开：每个游戏一个识别色，用来给卡片左侧色条 / 适用范围徽章上色。
    ///     以前所有卡片长一个样，鸣潮专属的 DLSS5、OilFX、Mod 修复器混在
    ///     全局卡片里看不出来，切到别的游戏也照样摆着。
    /// </summary>
    private static readonly Dictionary<string, Color> GameAccents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WuWa"] = Color.FromArgb(0xFF, 0xE5, 0x48, 0x4D),
        ["ZZZ"] = Color.FromArgb(0xFF, 0xEE, 0x9A, 0x3C),
        ["GI"] = Color.FromArgb(0xFF, 0x4A, 0x8F, 0xD8),
        ["HSR"] = Color.FromArgb(0xFF, 0x8B, 0x6F, 0xD6),
        ["Endfield"] = Color.FromArgb(0xFF, 0x5F, 0xA8, 0x7C),
        ["Neverness"] = Color.FromArgb(0xFF, 0xC9, 0x6F, 0xA8),
        ["Promilia"] = Color.FromArgb(0xFF, 0x4F, 0xA5, 0xC4)
    };

    internal static readonly Color GlobalAccent = Color.FromArgb(0xFF, 0x8A, 0x93, 0xA6);

    /// <summary>功能分类：分组展示的标题、说明和顺序（对齐新的分类版界面）。</summary>
    private static readonly (string Key, string Title, string Description)[] GroupDefinitions =
    [
        ("launcher", "启动器与加载链", "游戏启动入口与 Mod 加载框架，决定这次启动带不带 Mod"),
        ("render", "渲染与画质增强", "作用于画面本身的渲染、画质与帧生成增强"),
        ("effect", "Mod 效果类", "角色 / 画面的具体效果 Mod 与滤镜包"),
        ("tool", "Mod 工具与修复", "Mod 目录管理、冲突排查与一键修复"),
        ("store", "在线商店", "在线浏览、搜索、下载与更新检查"),
        ("other", "其它插件", "第三方与本地插件，由 plugin.json 自己声明")
    ];

    private static Color AccentFor(string? gameId) =>
        gameId is not null && GameAccents.TryGetValue(gameId, out var color) ? color : GlobalAccent;

    private string GameNameFor(string gameId) =>
        _localizer.GetLocalizedStringOrDefault(
            "/HomePreset/" + (GameCatalog.ById(gameId)?.NameKey ?? string.Empty),
            GameCatalog.ById(gameId)?.FallbackName ?? gameId);

    private readonly PluginDependencyService _dependencies = App.GetService<PluginDependencyService>();
    private readonly Dlss5PluginService _dlss5 = App.GetService<Dlss5PluginService>();
    private readonly IWindowManagerService _windowManager = App.GetService<IWindowManagerService>();
    private readonly NotificationManager _notifications = App.GetService<NotificationManager>();
    private readonly ILanguageLocalizer _localizer = App.GetService<ILanguageLocalizer>();
    private readonly GameKernelService _kernel = App.GetService<GameKernelService>();
    private readonly PluginCatalogService _catalog = App.GetService<PluginCatalogService>();
    private readonly GameDataRootService _dataRoot = App.GetService<GameDataRootService>();
    private readonly SelectedGameService _selectedGameService = App.GetService<SelectedGameService>();

    private PluginCard? _dlss5Card;
    private PluginCard? _modCard;
    private PluginCard? _fixerCard;
    private PluginCard? _f6Card;
    private PluginCard? _timbreCard;

    /// <summary>顶部那一排游戏头像。点哪个，下面的资源列表就换成哪个游戏的。</summary>
    public ObservableCollection<GameAvatarItem> Games { get; } = new();

    [ObservableProperty] private GameAvatarItem? _selectedGame;
    [ObservableProperty] private string _kernelStatusText = string.Empty;
    [ObservableProperty] private bool _canInstallKernel;

    public Visibility CanInstallKernelVisibility =>
        CanInstallKernel ? Visibility.Visible : Visibility.Collapsed;

    partial void OnCanInstallKernelChanged(bool value) =>
        OnPropertyChanged(nameof(CanInstallKernelVisibility));

    /// <summary>当前在看的那个游戏内核</summary>
    private GameDefinition CurrentGame =>
        GameCatalog.ById(SelectedGame?.Id) ?? GameCatalog.Fallback;

    /// <summary>现在是不是在「全局」视图（看所有插件、管全局配置）</summary>
    public bool IsGlobalView =>
        string.Equals(SelectedGame?.Id, GlobalId, StringComparison.OrdinalIgnoreCase);

    public FeatureAreaViewModel()
    {
        // 二开：这里一行都别加。
        // 以前在构造函数里用 .GetAwaiter().GetResult() 去取游戏信息和当前游戏 ——
        // 那是在 UI 线程上干等异步，结果就是「一点功能专区整个界面卡死」。
        // 加载一律挪到 OnNavigatedToAsync 里 await。
    }

    /// <summary>
    ///     插件目录：全局一份，GamesData\Plugins。
    ///     插件适用于哪些游戏由 plugin.json 的 games 字段定，不靠放的位置。
    /// </summary>
    public string PluginsFolderPath => _catalog.PluginsDirectory();

    partial void OnSelectedGameChanged(GameAvatarItem? value)
    {
        OnPropertyChanged(nameof(PluginsFolderPath));
        foreach (var game in Games)
            game.IsSelected = value is not null && ReferenceEquals(game, value);
    }

    public ObservableCollection<PluginCard> Plugins { get; } = new();

    /// <summary>
    ///     二开：分类视图。按功能分类把当前游戏能用的卡片分组，XAML 用分组标题 +
    ///     组内卡片渲染。Plugins 仍保留扁平集合（状态刷新 / 更新检查依赖它）。
    /// </summary>
    public ObservableCollection<PluginGroup> Groups { get; } = new();

    /// <summary>当前游戏筛选的说明文案（标题栏显示「仅显示适用于 XX 的功能」）。</summary>
    [ObservableProperty] private string _scopeHint = string.Empty;

    // 二开：导航框架调的是同步的 OnNavigatedTo，真正的加载丢给后台跑。
    // 不能在这里 .GetAwaiter().GetResult() —— 那会占住 UI 线程，页面直接卡死。
    public void OnNavigatedTo(object parameter) => _ = OnNavigatedToAsync(parameter);

    /// <summary>导航进来时才加载。全程 await，不占着 UI 线程。</summary>
    private async Task OnNavigatedToAsync(object parameter)
    {
        // 首页点灰态游戏跳过来时会带上游戏 Id，直接把头像栏选中它
        if (parameter is string gameId)
        {
            var match = Games.FirstOrDefault(game =>
                string.Equals(game.Id, gameId, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
                SelectedGame = match;
        }

        // 旧版插件放在各游戏目录下，进来先搬一次到全局目录（幂等，搬过就跳过）
        await Task.Run(() => _catalog.EnsureMigrated());

        await LoadGamesAsync();
        Reload();
        await CheckPluginUpdatesAsync();
    }

    /// <summary>头像栏：四个内核，没下载的画成灰的。</summary>
    private async Task LoadGamesAsync()
    {
        var current = SelectedGame?.Id;
        var currentCore = await _selectedGameService.GetSelectedGameAsync();
        var items = new List<GameAvatarItem>();

        foreach (var game in GameCatalog.All)
        {
            // 图标直接从包目录读，不初始化游戏 —— 以前没加载的游戏全显示成白块
            var iconPath = GameAssetsLocator.ResolveIconPath(_dataRoot, game);

            items.Add(new GameAvatarItem
            {
                Id = game.Id,
                Name = _localizer.GetLocalizedStringOrDefault("/HomePreset/" + game.NameKey, game.FallbackName),
                IconPath = iconPath,
                Icon = TryLoadImage(iconPath),
                IsInstalled = _kernel.IsInstalled(game),
                IsCurrent = string.Equals(game.Core.ToString(), currentCore, StringComparison.OrdinalIgnoreCase)
            });
        }

        // 「全局」放最前面：看所有插件、管全局配置（GamesData\Plugins）
        items.Insert(0, new GameAvatarItem
        {
            Id = GlobalId,
            Name = "全局",
            IsInstalled = true
        });

        Games.Clear();

        foreach (var item in items)
            Games.Add(item);

        SelectedGame = Games.FirstOrDefault(game => game.Id == current)
                       ?? Games.FirstOrDefault(game => game.IsCurrent)
                       ?? Games.FirstOrDefault();

        UpdateKernelStatus();
    }

    private void UpdateKernelStatus()
    {
        // 全局视图：不装内核这回事，状态行说明这里是干嘛的
        if (IsGlobalView)
        {
            CanInstallKernel = false;
            KernelStatusText = "全局配置 · 所有插件存放在 GamesData\\Plugins，适用于哪个游戏由插件自己声明";
            return;
        }

        var game = CurrentGame;

        CanInstallKernel = !_kernel.IsInstalled(game);
        KernelStatusText = CanInstallKernel
            ? string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_KernelMissing",
                "「{0}」的管理功能还没装到本机"), game.FallbackName)
            : string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_KernelReady",
                "「{0}」的管理功能已就绪"), game.FallbackName);
    }

    /// <summary>切换头像栏选中的游戏</summary>
    [RelayCommand]
    private void SelectGame(GameAvatarItem? target)
    {
        if (target is null)
            return;

        SelectedGame = target;
        UpdateKernelStatus();
        Reload();
    }

    /// <summary>按 Id 切换（页面里头像按钮把 Id 塞在 Tag 上，走这个入口）</summary>
    [RelayCommand]
    private void SelectGameById(string? gameId)
    {
        var match = Games.FirstOrDefault(game =>
            string.Equals(game.Id, gameId, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
            SelectGame(match);
    }

    private static ImageSource? TryLoadImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    ///     装内核。资源本来就打在包里，这里做的是登记 ——
    ///     登记完首页下拉和头像栏就不再把它当未下载了。
    /// </summary>
    [RelayCommand]
    private async Task InstallKernelAsync()
    {
        var game = CurrentGame;

        // 二开：装内核 = 把资源包（角色头像、Languages、那几个 json）装到 GamesData\<游戏>\ 下，
        // 管理功能仍在 Core。所以「安装」这一步是真的把资源搬过去了。
        await Task.Run(() => _kernel.Install(game, "local"));

        _notifications.ShowNotification(
            _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_KernelInstalled", "内核已安装"),
            string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_KernelInstalledBody",
                "「{0}」已经可以用了，回首页切换就能看到。"), game.FallbackName),
            TimeSpan.FromSeconds(6));

        await LoadGamesAsync();
        Reload();
    }

    /// <summary>
    ///     导入离线功能包。不是所有人都能连 GitHub，所以 zip 这条路必须通：
    ///     包里带 plugin.json 就认，根目录有就当一个插件，子目录有就分别算。
    /// </summary>
    [RelayCommand]
    private async Task ImportOfflinePackageAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".zip");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();

            if (file is null)
                return;

            var imported = await Task.Run(() => _catalog.ImportOfflinePackage(file.Path, CurrentGame.Id));

            _notifications.ShowNotification(
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ImportDone", "导入完成"),
                string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ImportDoneBody",
                    "导入了 {0} 个功能包，放在：\n{1}"), imported.Count, _catalog.PluginsDirectory(CurrentGame.Id)),
                TimeSpan.FromSeconds(8));

            Reload();
        }
        catch (Exception e)
        {
            _notifications.ShowNotification(
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ImportFailed", "导入失败"),
                e.Message, TimeSpan.FromSeconds(8));
        }
    }

    /// <summary>给想自己写插件的人一个能照着填的模板目录</summary>
    [RelayCommand]
    private void CreatePluginTemplate()
    {
        try
        {
            var directory = _catalog.WriteTemplate(CurrentGame.Id, "my-plugin");

            _notifications.ShowNotification(
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_TemplateCreated", "模板已生成"),
                directory, TimeSpan.FromSeconds(8));

            Reload();
        }
        catch (Exception e)
        {
            _notifications.ShowNotification(
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ImportFailed", "导入失败"),
                e.Message, TimeSpan.FromSeconds(8));
        }
    }

    public void OnNavigatedFrom()
    {
    }

    /// <summary>
    ///     二开：密钥状态变了（用户点了密钥 exe 又切回窗口）时由 ShellPage 调，
    ///     重建一次卡片，让功能专区里的 GameBanana 卡立刻出现/消失，
    ///     不用先切到别的页面再回来。
    /// </summary>
    public void RefreshForStoreKey() => Reload();

    private void Reload()
    {
        Plugins.Clear();

        _dlss5Card = new PluginCard
        {
            Name = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5CardName", "DLSS5 渲染链"),
            Glyph = "\uE7FC",
            BadgeBackground = new SolidColorBrush(ActiveTint),
            BadgeForeground = new SolidColorBrush(ActiveText),
            SecondaryText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_SourceLabel", "说明"),
            SecondaryCommand = OpenDlss5SourceCommand,
            PrimaryCommand = Dlss5PrimaryCommand,
            ToggleCommand = ToggleDlss5Command
        };

        _modCard = new PluginCard
        {
            Name = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModCardName", "Mod 加载"),
            Glyph = "\uE74C",
            AppIcon = ToolIcon("xxmi.png"),
            BadgeBackground = new SolidColorBrush(ActiveTint),
            BadgeForeground = new SolidColorBrush(ActiveText),
            SecondaryText = "XXMI",
            SecondaryCommand = OpenXxmiCommand,
            PrimaryCommand = ModPrimaryCommand,
            ToggleCommand = ToggleModCommand
        };

        _fixerCard = new PluginCard
        {
            Name = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_FixerCardName", "Mod 修复器"),
            Glyph = "\uE90F",
            BadgeBackground = new SolidColorBrush(ActiveTint),
            BadgeForeground = new SolidColorBrush(ActiveText),
            SecondaryText = "GitHub",
            SecondaryCommand = OpenFixerSourceCommand,
            PrimaryCommand = FixerPrimaryCommand
        };

        // 二开：F6 Launcher —— 原神/绝区零/崩铁/蓝色星原 的 DLSS5、ReShade 注入启动器，
        // 支持 Mod 共存。便携外部工具：探测到 exe 就摆「启动」，没装就引导去 GitHub。
        _f6Card = new PluginCard
        {
            Name = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_F6CardName", "F6 启动器"),
            Glyph = "\uE945",
            AppIcon = ToolIcon("f6.png"),
            BadgeBackground = new SolidColorBrush(ActiveTint),
            BadgeForeground = new SolidColorBrush(ActiveText),
            SecondaryText = "GitHub",
            SecondaryCommand = OpenF6SourceCommand,
            PrimaryCommand = F6PrimaryCommand
        };

        // 二开：Timbre —— 鸣潮 DX12 启动器（overTone 配套，解决 DX12 模式下的问题）。
        _timbreCard = new PluginCard
        {
            Name = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_TimbreCardName", "Timbre 启动器"),
            Glyph = "\uE768",
            AppIcon = ToolIcon("timbre.png"),
            BadgeBackground = new SolidColorBrush(ActiveTint),
            BadgeForeground = new SolidColorBrush(ActiveText),
            SecondaryText = "GitHub",
            SecondaryCommand = OpenTimbreSourceCommand,
            PrimaryCommand = TimbrePrimaryCommand
        };

        // 二开：GameBanana 改为独立插件（GamesData\Plugins\GameBananaStore），
        // 由 AddDiscoveredPlugins 扫描 plugin.json 出卡，不再内置硬编码卡片。

        // 二开：原来的「GameBanana 同步 / 开发中 / 敬请期待」占位卡按需求去掉了，
        // 不再在功能专区摆一张永远点不动的空卡。

        // 二开：内置功能全部标「鸣潮专属」—— DLSS5 / Mod 加载 / Mod 修复器
        // 本来就只对这个游戏生效，以前不带标注，切到别的游戏也照样摆着，
        // 看起来像全局功能。现在按适用范围过滤 + 卡片上带游戏色条和徽章。
        ApplyScope(_dlss5Card, "render", "WuWa");
        // 二开：Mod 加载（XXMI）官方支持 GIMI/SRMI/ZZMI/WWMI/EFMI 等一票导入器，
        // 项目里 7 款游戏（WuWa/ZZZ/GI/HSR/Endfield/Neverness/Promilia）全配了映射，
        // 直接标全局通用 —— 不再是鸣潮专属，每个游戏下都能看到这张卡。
        ApplyScope(_modCard, "launcher");
        ApplyScope(_fixerCard, "tool", "WuWa");
        ApplyScope(_f6Card, "launcher", "GI", "ZZZ", "HSR", "Promilia");
        ApplyScope(_timbreCard, "launcher", "WuWa");

        Plugins.Add(_dlss5Card);
        Plugins.Add(_modCard);
        Plugins.Add(_fixerCard);
        Plugins.Add(_f6Card);
        Plugins.Add(_timbreCard);

        AddDiscoveredPlugins();
        AddRecommendedPlugins();
        RefreshCards();
        RebuildGroups();
    }

    /// <summary>
    ///     二开：加载随程序发布的工具应用图标（Assets\ToolIcons\）。
    ///     从各工具的本体 exe / 官方包里提取好的 logo，找不到返回 null 走字形回退。
    /// </summary>
    private static ImageSource? ToolIcon(string fileName) =>
        TryLoadImage(Path.Combine(AppContext.BaseDirectory, "Assets", "ToolIcons", fileName));

    /// <summary>给卡片标注适用范围和分类（色条 / 徽章 / 筛选都靠这几个字段）。</summary>
    private void ApplyScope(PluginCard card, string groupKey, params string[] gameIds)
    {
        card.GroupKey = groupKey;
        card.ScopeGameIds = gameIds.Length == 0 ? [] : gameIds;
        card.IsGlobalScope = gameIds.Length == 0;

        var accent = gameIds.Length == 0 ? GlobalAccent : AccentFor(gameIds[0]);
        card.ScopeAccent = new SolidColorBrush(accent);
        card.ScopeBadgeBackground = new SolidColorBrush(
            Color.FromArgb(0x22, accent.R, accent.G, accent.B));

        card.ScopeLabel = gameIds.Length == 0
            ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ScopeGlobal", "全局通用")
            : string.Join(" · ", gameIds.Select(GameNameFor));
    }

    /// <summary>
    ///     二开：老插件的 plugin.json 里 Games 是空的（早期当全局通用发过），
    ///     但 OilFX 实际只给鸣潮用。这里按 Id 兜底修正适用范围，
    ///     不用去改用户机器上已经装好的 manifest。
    /// </summary>
    private static string[] ScopeGamesFor(PluginManifest plugin)
    {
        if (plugin.Games.Count > 0)
            return plugin.Games.ToArray();

        if (plugin.Id.Equals("OilFX", StringComparison.OrdinalIgnoreCase))
            return ["WuWa"];

        return [];
    }

    /// <summary>是不是 GameBanana 商城插件（密钥壳要按它决定显隐）。</summary>
    private static bool IsStorePlugin(string id) =>
        id.Contains("GameBanana", StringComparison.OrdinalIgnoreCase) ||
        id.Contains("banana", StringComparison.OrdinalIgnoreCase);

    /// <summary>按插件 Id / manifest 的 category 推断功能分类。</summary>
    private static string InferGroup(PluginManifest plugin)
    {
        if (!string.IsNullOrWhiteSpace(plugin.Category))
        {
            var declared = plugin.Category.Trim().ToLowerInvariant();
            if (GroupDefinitions.Any(g => g.Key == declared))
                return declared;
        }

        var id = plugin.Id.ToLowerInvariant();
        if (id.Contains("banana") || id.Contains("store")) return "store";
        if (id.Contains("oilfx") || id.Contains("shader") || id.Contains("filter")) return "effect";
        if (id.Contains("fix") || id.Contains("repair") || id.Contains("tool")) return "tool";
        if (id.Contains("dlss") || id.Contains("render") || id.Contains("fg")) return "render";
        if (id.Contains("xxmi") || id.Contains("launcher") || id.Contains("loader")) return "launcher";
        return "other";
    }

    /// <summary>
    ///     重建分类视图：全局视图显示全部（每张卡带适用范围徽章），
    ///     游戏视图只显示适用于该游戏 + 全局通用的功能。
    /// </summary>
    private void RebuildGroups()
    {
        Groups.Clear();

        var visible = Plugins
            .Where(card => IsGlobalView || card.AppliesTo(CurrentGame.Id))
            .ToList();

        ScopeHint = IsGlobalView
            ? _localizer.GetLocalizedStringOrDefault(
                "/HomePreset/Feature_ScopeHintGlobal", "全部功能 · 卡片上标出各自适用的游戏")
            : string.Format(_localizer.GetLocalizedStringOrDefault(
                    "/HomePreset/Feature_ScopeHintGame", "仅显示适用于 {0} 及全局通用的功能"),
                GameNameFor(CurrentGame.Id));

        foreach (var (key, title, description) in GroupDefinitions)
        {
            var cards = visible.Where(card => card.GroupKey == key).ToList();
            if (cards.Count == 0)
                continue;

            var group = new PluginGroup
            {
                Title = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Group_" + key, title),
                Description = _localizer.GetLocalizedStringOrDefault(
                    "/HomePreset/Feature_GroupDesc_" + key, description),
                CountText = cards.Count.ToString()
            };

            foreach (var card in cards)
                group.Cards.Add(card);

            Groups.Add(group);
        }
    }

    /// <summary>
    ///     扫插件目录，把第三方功能也列出来。
    ///     谁写的都行 —— 只要按约定在目录里放一个 plugin.json 就认，
    ///     不用改管理器、也不用走我们的编译流程。这就是「加功能不用重写管理器」的入口。
    /// </summary>
    private void AddDiscoveredPlugins()
    {
        IReadOnlyList<PluginManifest> found;

        try
        {
            // 全局视图全列出来（各自标注适用范围），游戏视图只列适用的
            found = IsGlobalView ? _catalog.ScanAll() : _catalog.Scan(CurrentGame.Id);
        }
        catch (Exception)
        {
            return;
        }

        foreach (var plugin in found)
        {
            // 二开：商城密钥壳 —— 没激活时，连功能专区里的 GameBanana 卡也不摆，
            // 别人看到的就是一个纯 Mod 管理器，看不出有在线商店。
            if (!StoreKeyService.IsUnlocked && IsStorePlugin(plugin.Id))
                continue;

            var captured = plugin;

            // 适用范围现在由卡片顶部的游戏徽章 + 色条承担（中文游戏名），
            // 不再往描述里塞「适用：WuWa」这种 Id 文本。
            var description = string.IsNullOrWhiteSpace(plugin.Description)
                ? plugin.DirectoryPath
                : plugin.Description;

            var card = new PluginCard
            {
                Name = plugin.Name,
                Glyph = string.IsNullOrWhiteSpace(plugin.Glyph) ? "\uE9F0" : plugin.Glyph,
                BadgeBackground = new SolidColorBrush(MutedTint),
                BadgeForeground = new SolidColorBrush(MutedText),
                Description = description,
                // 已识别 = 可用状态，状态徽章（StatusBrush）按 IsAvailable 变绿
                IsAvailable = !plugin.IsToggle,
                Status = plugin.IsToggle
                    ? _localizer.GetLocalizedStringOrDefault(plugin.Enabled
                        ? "/HomePreset/Feature_StatusDeployed"
                        : "/HomePreset/Feature_StatusNotDeployed", plugin.Enabled ? "已部署" : "未部署")
                    : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusDiscovered", "已识别"),
                PrimaryText = plugin.IsAction
                    ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_RunPlugin", "浏览")
                    : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DetailsLabel", "详情"),
                SecondaryText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_OpenFolderButton", "打开文件夹"),
                SecondaryCommand = OpenPluginsFolderCommand,
                SwitchVisible = plugin.IsToggle,
                SwitchOn = plugin.Enabled,
                Manifest = plugin
            };

            ApplyScope(card, InferGroup(captured), ScopeGamesFor(captured));
            card.ToggleCommand = new AsyncRelayCommand(() => ToggleDiscoveredAsync(card, captured));
            card.PrimaryCommand = new AsyncRelayCommand(() => RunDiscoveredAsync(captured));

            Plugins.Add(card);
        }
    }

    private async Task ToggleDiscoveredAsync(PluginCard card, PluginManifest plugin)
    {
        await Task.Run(() => _catalog.SetEnabled(plugin, !plugin.Enabled));

        card.SwitchOn = plugin.Enabled;
        card.Status = plugin.Enabled
            ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusDeployed", "已部署")
            : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusNotDeployed", "未部署");
    }

    /// <summary>
    ///     二开：官方插件库（omnix-plugins）里我们自己的插件。
    ///     插件不在发布包里（GamesData\Plugins 跟着用户机器走），所以别人拿到的
    ///     OMniX 一开始没有这两张卡 —— 这里补上「未安装」状态的推荐卡，
    ///     点「下载插件」直接从 GitHub 拉 zip 装进插件目录，装完重新扫描出正式卡。
    /// </summary>
    /// <summary>Group/ScopeGames：二开新增，推荐卡也要标功能分类与适用游戏。</summary>
    private sealed record RecommendedPlugin(
        string Id, string Name, string Glyph, string Description, string ZipUrl, string RepoUrl,
        string ManifestUrl, string Group, params string[] ScopeGames);

    private static readonly RecommendedPlugin[] RecommendedPlugins =
    {
        new("OilFX", "OilFX 油光效果", "\uE9F0",
            "给任意mod加油光/湿身效果：一键安装框架，按mod注入皮肤与调节项，游戏内 Alt+小键盘热调。",
            "https://raw.githubusercontent.com/aiertana/omnix-plugins/main/OilFX/OilFX-plugin.zip",
            "https://github.com/aiertana/omnix-plugins/tree/main/OilFX",
            "https://raw.githubusercontent.com/aiertana/omnix-plugins/main/OilFX/plugin.json",
            "effect", "WuWa"),
        new("GameBananaStore", "GameBanana", "\uE8F1",
            "在线浏览/搜索/下载 GameBanana 的 Mod，点卡片打开下载页，装到选定的角色目录。",
            "https://raw.githubusercontent.com/aiertana/omnix-plugins/main/GameBananaStore/GameBananaStore-plugin.zip",
            "https://github.com/aiertana/omnix-plugins/tree/main/GameBananaStore",
            "https://raw.githubusercontent.com/aiertana/omnix-plugins/main/GameBananaStore/plugin.json",
            "store")
    };

    private void AddRecommendedPlugins()
    {
        HashSet<string> installed;

        try
        {
            installed = Directory.EnumerateDirectories(_catalog.PluginsDirectory())
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return;
        }

        foreach (var plugin in RecommendedPlugins)
        {
            // 二开：商城密钥壳 —— 没激活时不推 GameBanana 下载卡，
            // 免得「未安装」状态把在线商店的存在露出来。
            if (!StoreKeyService.IsUnlocked && IsStorePlugin(plugin.Id))
                continue;

            // 已装的话 AddDiscoveredPlugins 已经扫出正式卡了，别重复摆
            if (installed.Contains(plugin.Id))
                continue;

            var card = new PluginCard
            {
                Name = plugin.Name,
                Glyph = plugin.Glyph,
                BadgeBackground = new SolidColorBrush(MutedTint),
                BadgeForeground = new SolidColorBrush(MutedText),
                Description = plugin.Description,
                IsAvailable = false,
                Status = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusNotInstalled", "未安装"),
                PrimaryText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DownloadPlugin", "下载插件"),
                SecondaryText = "GitHub",
                Manifest = null
            };

            ApplyScope(card, plugin.Group, plugin.ScopeGames);
            var captured = plugin;
            card.PrimaryCommand = new AsyncRelayCommand(() => DownloadRecommendedPluginAsync(card, captured));
            card.SecondaryCommand = new RelayCommand(() => _dependencies.OpenUrl(captured.RepoUrl));

            Plugins.Add(card);
        }
    }

    /// <summary>
    ///     二开：检查官方插件库有没有新版本（拉 raw plugin.json 对比本地 Version）。
    ///     有新版本就把已安装插件的卡改成「更新 x.y.z」状态，点主按钮直接下载覆盖安装。
    ///     网络不通就静默跳过（插件更新不是关键路径，别弹错打扰人）。
    /// </summary>
    private int _updateCheckInFlight;

    private async Task CheckPluginUpdatesAsync()
    {
        // 防重入：下载完成后的 Reload 也会走到这里
        if (Interlocked.Exchange(ref _updateCheckInFlight, 1) == 1)
            return;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OMniX");

            foreach (var plugin in RecommendedPlugins)
            {
                try
                {
                    // 没装的不用查（未安装卡有「下载插件」按钮，本来就能装最新的）
                    var localManifest = Path.Combine(_catalog.PluginsDirectory(), plugin.Id, "plugin.json");
                    if (!File.Exists(localManifest))
                        continue;

                    var local = PluginManifest.FromJson(await File.ReadAllTextAsync(localManifest));
                    if (local is null || !Version.TryParse(local.Version, out var localVer))
                        continue;

                    var remote = PluginManifest.FromJson(await client.GetStringAsync(plugin.ManifestUrl));
                    if (remote is null || !Version.TryParse(remote.Version, out var remoteVer))
                        continue;

                    if (remoteVer <= localVer)
                        continue;

                    // 已安装插件的正式卡：主按钮换成「更新」，点它走同一条下载导入通道
                    var card = Plugins.FirstOrDefault(p => p.Manifest is not null &&
                        string.Equals(p.Manifest.Id, plugin.Id, StringComparison.OrdinalIgnoreCase));

                    if (card is null)
                        continue;

                    card.IsAvailable = false;
                    card.Status = string.Format(
                        _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusHasUpdate", "有新版本 {0}"),
                        remoteVer);
                    card.PrimaryText = string.Format(
                        _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_UpdateTo", "更新到 {0}"),
                        remoteVer);
                    card.PrimaryCommand = new AsyncRelayCommand(() => DownloadRecommendedPluginAsync(card, plugin));
                }
                catch (Exception)
                {
                    // 单个插件检查失败不挡别的
                }
            }
        }
        catch (Exception)
        {
            // 静默：没有网也要能用
        }
        finally
        {
            Interlocked.Exchange(ref _updateCheckInFlight, 0);
        }
    }

    private async Task DownloadRecommendedPluginAsync(PluginCard card, RecommendedPlugin plugin)
    {
        if (card.IsDownloading)
            return;

        card.IsDownloading = true;
        card.PrimaryEnabled = false;
        card.DownloadIndeterminate = true;
        card.DownloadPercent = 0;
        card.DownloadText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Preparing", "正在准备…");

        var tempZip = Path.Combine(Path.GetTempPath(), $"omni-plugin-{plugin.Id}-{Guid.NewGuid():N}.zip");

        try
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OMniX");

            using var response = await client.GetAsync(plugin.ZipUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? -1;

            await using var source = await response.Content.ReadAsStreamAsync();
            await using var target = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long received = 0;
            int read;

            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read));
                received += read;

                if (total > 0)
                {
                    card.DownloadIndeterminate = false;
                    card.DownloadPercent = received * 100.0 / total;
                    card.DownloadText = $"{received / 1024.0 / 1024.0:F1} / {total / 1024.0 / 1024.0:F1} MB";
                }
                else
                {
                    card.DownloadText = $"{received / 1024.0 / 1024.0:F1} MB";
                }
            }

            card.DownloadIndeterminate = true;
            card.DownloadText = _localizer.GetLocalizedStringOrDefault("/ServicesMsg/PluginDepSvc_Extracting", "正在解压…");

            // 复用离线包导入：认 plugin.json、目录名规范，和手动导入完全同一条路
            await Task.Run(() => _catalog.ImportOfflinePackage(tempZip, GlobalId));

            _notifications.ShowNotification(
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationPluginInstalled", "插件已安装"),
                string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationPluginInstalledBody", "{0} 已装进插件文件夹，功能专区重新出卡。"), plugin.Name),
                TimeSpan.FromSeconds(8));
        }
        catch (Exception e)
        {
            _notifications.ShowNotification(
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationDownloadFailed", "下载失败"),
                e.Message + "\n也可以手动下载 zip 后用「导入离线包」。",
                TimeSpan.FromSeconds(10));
        }
        finally
        {
            try { File.Delete(tempZip); } catch { /* 无所谓 */ }

            card.IsDownloading = false;
            card.PrimaryEnabled = true;
            card.DownloadIndeterminate = false;
            Reload();
        }
    }

    private async Task RunDiscoveredAsync(PluginManifest plugin)
    {
        // 二开：GameBanana 商店融进主窗口，点「浏览」直接去侧栏页，不再走激活器弹窗
        if (plugin.Id.Equals("GameBananaStore", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToGameBananaPage();
            return;
        }

        if (plugin.IsAction && !string.IsNullOrWhiteSpace(plugin.Entry))
        {
            var entry = Path.Combine(plugin.DirectoryPath, plugin.Entry);

            if (File.Exists(entry))
            {
                Process.Start(new ProcessStartInfo(entry)
                {
                    WorkingDirectory = plugin.DirectoryPath,
                    UseShellExecute = true
                });
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(plugin.SourceUrl))
        {
            _dependencies.OpenUrl(plugin.SourceUrl);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(plugin.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            _notifications.ShowNotification(
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ImportFailed", "导入失败"),
                e.Message, TimeSpan.FromSeconds(6));
        }
    }

    /// <summary>把检测结果写回卡片：状态、描述、按钮文案、开关位置。</summary>
    private void RefreshCards()
    {
        var state = _dlss5.Detect();
        var deps = _dependencies.Detect();

        if (_dlss5Card is not null)
        {
            _dlss5Card.IsAvailable = state.Deployed;
            _dlss5Card.Status = state.Deployed
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusDeployed", "已部署")
                : deps.KitReady
                    ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusNotDeployed", "未部署")
                    : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusNoKit", "未下载部署包");

            _dlss5Card.Description = state.Deployed
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5DescDeployed", "加载器已铺进游戏目录，开关可以随时卸载。")
                : deps.KitReady
                    ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5DescKitReady", "部署包已就位，点下方开关把它铺进游戏目录（需要管理员权限）。")
                    : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5DescNoKit", "还没有部署包，点「下载部署包」自动拉取最新版，下完会自动部署。");

            _dlss5Card.PrimaryText = deps.KitReady ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5PrimaryConfig", "配置") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5PrimaryDownload", "下载部署包");

            // 没部署包时只留「下载部署包」，别摆一个点了还要先配路径的开关
            _dlss5Card.SwitchVisible = state.Deployed || deps.KitReady;
            _dlss5Card.SwitchEnabled = !_dlss5Card.IsDownloading;
            _dlss5Card.SwitchOn = state.Deployed;
            _dlss5Card.SwitchToolTip = state.Deployed
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5SwitchTipUninstall", "把加载链从游戏目录卸掉")
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5SwitchTipDeploy", "把加载链部署进游戏目录（需要管理员权限）");
            _dlss5Card.ToggleText = state.Deployed ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5ToggleUninstall", "卸载") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Dlss5ToggleDeploy", "部署");
        }

        if (_modCard is not null)
        {
            // 二开：XXMI 是多游戏 Mod 加载平台 —— 导入器简称随游戏走
            // （鸣潮 WWMI / 绝区零 ZZMI / 原神 GIMI / 崩铁 SRMI / Endfield EFMI…），
            // 文案不再写死 WWMI。加载链开关是鸣潮 DLSS5 部署链专属，
            // 其他游戏的 Mod 由 XXMI 启动器自己管，开关只在鸣潮下摆出来。
            // CurrentGame = 头像栏里筛选的游戏；GameContext 是启动时按内核定死的，
            // 切游戏头像不会变，用它写文案会永远停在 WWMI。
            // 全局视图没有具体游戏，用 XXMI 的多导入器总述，不写死某一个简称。
            var isGlobal = IsGlobalView;
            var importer = CurrentGame.ImporterShortName;
            var wuwaChain = !isGlobal && string.Equals(CurrentGame.Id, "WuWa", StringComparison.OrdinalIgnoreCase);

            _modCard.IsAvailable = deps.ModReady;
            _modCard.Status = !deps.ModReady
                ? deps.XxmiReady
                    ? isGlobal
                        ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusMissingImporterGlobal", "缺导入器")
                        : string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusMissingImporter", "缺 {0}"), importer)
                    : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusMissingXxmi", "缺 XXMI")
                : !wuwaChain
                    ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusPortableReady", "已就绪")
                    : state.ModLoaderActive
                        ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusModEnabled", "Mod 已启用")
                        : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusModDisabled", "Mod 已停用");

            _modCard.Description = isGlobal
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModDescGlobal",
                    "XXMI 统一管理 GIMI / SRMI / ZZMI / WWMI / EFMI 等各游戏导入器，是多个游戏的 Mod 加载入口。")
                : !deps.ModReady
                    ? deps.XxmiReady
                        ? string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModDescXxmiReady", "XXMI 里设好游戏路径后，它会自动把 {0} 下载下来。"), importer)
                        : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModDescNoXxmi", "还没有 XXMI，点「下载 XXMI」拉取便携版，解压即可用。")
                    : !wuwaChain
                        ? string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModDescXxmiManaged", "{0} 已就位，Mod 由 XXMI 启动器统一管理。"), importer)
                        : string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModDescReady", "{0} 已就位，开关控制这次启动带不带 Mod。"), importer);

            // 二开：Mod 加载改为以 XXMI 启动器为主入口 —— 主按钮直接拉起
            // XXMI Launcher 本体（在里面装导入器/管 Mod），Mods 目录挪到次按钮。
            _modCard.PrimaryText = deps.XxmiReady
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModPrimaryLaunchXxmi", "启动 XXMI")
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModPrimaryDownloadXxmi", "下载 XXMI");
            _modCard.SecondaryText = deps.ModReady
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModSecondaryModsDir", "Mods 目录")
                : "XXMI";
            _modCard.SecondaryCommand = deps.ModReady ? OpenWwmiModsCommand : OpenXxmiCommand;

            // 依赖不齐就先别摆开关，点了也没用；非鸣潮游戏没有部署链开关可摆
            _modCard.SwitchVisible = deps.ModReady && wuwaChain;
            _modCard.SwitchEnabled = !_modCard.IsDownloading;
            _modCard.SwitchOn = state.ModLoaderActive;
            _modCard.SwitchToolTip = !state.Deployed
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModSwitchTipNotDeployed", "加载链还没部署，现在启动游戏不加载 Mod；打开会顺手把加载链装上")
                : state.ModLoaderActive
                    ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModSwitchTipDisabled", "关掉后启动游戏不加载 Mod")
                    : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModSwitchTipEnabled", "打开后启动游戏会加载 Mod");
            _modCard.ToggleText = state.ModLoaderActive ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModToggleDisable", "停用") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModToggleEnable", "启用");
        }

        if (_fixerCard is not null)
        {
            // 用户自己从 GitHub 下好丢进插件文件夹的也算数
            var localExe = ModFixerService.Instance.FindLocalExe();

            _fixerCard.IsAvailable = localExe is not null;
            _fixerCard.Status = localExe is null ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusFixerNotDownloaded", "未下载") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusFixerReady", "已就绪");
            _fixerCard.Description = localExe is null
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_FixerDescNotDownloaded", "Wuwa_Mod_Fixer 独立运行。也可以自己下好丢进插件文件夹，点修复时直接认。")
                : string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_FixerDescReady", "用的是 {0}，点角色的修复按钮就会跑它。"), Path.GetFileName(localExe));
            _fixerCard.PrimaryText = localExe is null ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_FixerPrimaryDownload", "下载修复器") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_FixerPrimaryOpenFolder", "打开文件夹");
        }

        // 二开：F6 Launcher 卡 —— 便携工具，探测到 exe 就是「已就绪」，点主按钮直接拉起
        if (_f6Card is not null)
        {
            _f6Card.IsAvailable = deps.F6Ready;
            _f6Card.Status = deps.F6Ready
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusPortableReady", "已就绪")
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusPortableMissing", "未安装");
            _f6Card.Description = deps.F6Ready
                ? string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_F6DescReady",
                        "用的是 {0}，点「启动 F6」直接拉起：DLSS5 / ReShade 注入，支持 Mod 共存。"),
                    deps.F6LauncherPath)
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_F6DescMissing",
                    "F6 Launcher：原神 / 绝区零 / 崩铁 / 蓝色星原 的 DLSS5 与 ReShade 注入启动器。点「下载插件」去 GitHub 拉便携版。");
            _f6Card.PrimaryText = deps.F6Ready
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_F6PrimaryLaunch", "启动 F6")
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DownloadPlugin", "下载插件");
        }

        // 二开：Timbre 卡 —— 鸣潮 DX12 启动器
        if (_timbreCard is not null)
        {
            _timbreCard.IsAvailable = deps.TimbreReady;
            _timbreCard.Status = deps.TimbreReady
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusPortableReady", "已就绪")
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_StatusPortableMissing", "未安装");
            _timbreCard.Description = deps.TimbreReady
                ? string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_TimbreDescReady",
                        "用的是 {0}，点「启动 Timbre」以 DX12 模式启动鸣潮（overTone 配套）。"),
                    deps.TimbrePath)
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_TimbreDescMissing",
                    "Timbre：鸣潮 DX12 启动器（overTone 配套）。点「下载插件」去 GitHub 拉最新版。");
            _timbreCard.PrimaryText = deps.TimbreReady
                ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_TimbrePrimaryLaunch", "启动 Timbre")
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DownloadPlugin", "下载插件");
        }
    }

    /// <summary>
    ///     DLSS5 卡主按钮：没包就下载（下完自动部署），有包就打开配置。
    /// </summary>
    [RelayCommand]
    private async Task Dlss5PrimaryAsync()
    {
        if (_dlss5Card is null)
            return;

        if (_dependencies.Detect().KitReady)
        {
            await OpenDlss5SetupAsync();
            return;
        }

        await DownloadKitAsync(_dlss5Card);
    }

    /// <summary>
    ///     Mod 卡主按钮：有 XXMI 就直接启动 XXMI 启动器本体（Mod 加载的主入口），
    ///     没有就下载便携版。Mods 目录在次按钮里。
    /// </summary>
    [RelayCommand]
    private async Task ModPrimaryAsync()
    {
        if (_modCard is null)
            return;

        var deps = _dependencies.Detect();

        if (deps.XxmiReady)
        {
            LaunchExternalTool(deps.XxmiLauncherPath);
            return;
        }

        await DownloadXxmiAsync(_modCard);
    }

    /// <summary>
    ///     二开：拉起外部便携工具（XXMI 启动器 / F6 / Timbre）。
    ///     工作目录设成 exe 所在目录 —— 这类便携工具基本都按相对路径找自己的资源。
    /// </summary>
    private void LaunchExternalTool(string exePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty
            });

            Serilog.Log.Information("外部工具已启动：{Exe}", exePath);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "外部工具启动失败：{Exe}", exePath);
            _notifications.ShowNotification(
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_LaunchFailed", "启动失败"),
                ex.Message, TimeSpan.FromSeconds(8));
        }
    }

    /// <summary>F6 卡主按钮：装了就启动，没装去 GitHub releases。</summary>
    [RelayCommand]
    private void F6Primary()
    {
        var deps = _dependencies.Detect();

        if (deps.F6Ready)
        {
            LaunchExternalTool(deps.F6LauncherPath);
            return;
        }

        _dependencies.OpenUrl(PluginDependencyService.F6RepoUrl);
    }

    [RelayCommand]
    private void OpenF6Source() => _dependencies.OpenUrl(PluginDependencyService.F6RepoUrl);

    /// <summary>Timbre 卡主按钮：装了就启动，没装去 GitHub releases。</summary>
    [RelayCommand]
    private void TimbrePrimary()
    {
        var deps = _dependencies.Detect();

        if (deps.TimbreReady)
        {
            LaunchExternalTool(deps.TimbrePath);
            return;
        }

        _dependencies.OpenUrl(PluginDependencyService.TimbreRepoUrl);
    }

    [RelayCommand]
    private void OpenTimbreSource() => _dependencies.OpenUrl(PluginDependencyService.TimbreRepoUrl);

    private async Task DownloadKitAsync(PluginCard card)
    {
        if (card.IsDownloading)
            return;

        card.IsDownloading = true;
        card.PrimaryEnabled = false;
        card.SwitchEnabled = false;
        card.DownloadIndeterminate = true;
        card.DownloadPercent = 0;
        card.DownloadText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DownloadPreparing", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/HomePreset/Feature_Preparing", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/HomePreset/Feature_Preparing", "正在准备…")));

        var progress = new Progress<DownloadProgress>(p =>
        {
            card.DownloadIndeterminate = p.Percent < 0;
            card.DownloadPercent = p.Percent < 0 ? 0 : p.Percent;
            card.DownloadText = p.Text;
        });

        try
        {
            var result = await _dependencies.DownloadLatestKitAsync(PluginDependencyService.PluginsRoot, progress,
                CancellationToken.None);

            if (!result.Success)
            {
                _notifications.ShowNotification(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationDownloadFailed", "下载失败"), result.Message, TimeSpan.FromSeconds(10));
                return;
            }

            _notifications.ShowNotification(result.Message, _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationAutoDeploying", "正在自动部署到游戏目录…"), TimeSpan.FromSeconds(6));

            card.DownloadText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DeployingText", "正在部署…");
            card.DownloadIndeterminate = true;

            await AutoDeployAsync();
        }
        finally
        {
            card.IsDownloading = false;
            card.PrimaryEnabled = true;
            card.DownloadIndeterminate = false;
            RefreshCards();
        }
    }

    private async Task DownloadXxmiAsync(PluginCard card)
    {
        if (card.IsDownloading)
            return;

        card.IsDownloading = true;
        card.PrimaryEnabled = false;
        card.DownloadIndeterminate = true;
        card.DownloadPercent = 0;
        card.DownloadText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DownloadPreparing", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/HomePreset/Feature_Preparing", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/HomePreset/Feature_Preparing", "正在准备…")));

        var progress = new Progress<DownloadProgress>(p =>
        {
            card.DownloadIndeterminate = p.Percent < 0;
            card.DownloadPercent = p.Percent < 0 ? 0 : p.Percent;
            card.DownloadText = p.Text;
        });

        try
        {
            var result = await _dependencies.DownloadLatestXxmiAsync(progress, CancellationToken.None);

            _notifications.ShowNotification(result.Success ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationXxmiDownloaded", "XXMI 已下载") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationDownloadFailed", "下载失败"), result.Message,
                TimeSpan.FromSeconds(10));

            if (!result.Success)
                return;

            await OpenFolderAsync(Path.GetDirectoryName(result.LauncherPath) ?? result.XxmiRoot);
        }
        finally
        {
            card.IsDownloading = false;
            card.PrimaryEnabled = true;
            card.DownloadIndeterminate = false;
            RefreshCards();
        }
    }

    /// <summary>下载完顺手把加载链铺进游戏目录，省得再点一次。</summary>
    private async Task AutoDeployAsync()
    {
        var state = _dlss5.Detect();

        if (!state.Ready)
        {
            _notifications.ShowNotification(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationAutoDeployFailedTitle", "还没法自动部署"),
                _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationAutoDeployFailedBody", "游戏可执行文件或部署包目录不对，点「配置」手动补一下。"), TimeSpan.FromSeconds(10));
            return;
        }

        var result = await _dlss5.SetEnabledAsync(true);

        _notifications.ShowNotification(
            result.Success && !result.NeedsSetup && !result.UserCancelled ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationChainDeployed", "渲染链已部署") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationAutoDeployNotSuccess", "自动部署未成功"),
            result.Message, TimeSpan.FromSeconds(10));
    }

    /// <summary>DLSS5 卡开关：部署 / 卸载加载链。</summary>
    [RelayCommand]
    private async Task ToggleDlss5Async()
    {
        if (_dlss5Card is null)
            return;

        var state = _dlss5.Detect();

        // 按钮上写的是「卸载 / 部署」，也就是下一步要做的动作，跟当前状态相反
        var enable = !state.Deployed;

        if (enable == state.Deployed)
            return;

        _dlss5Card.SwitchEnabled = false;

        try
        {
            if (!enable)
            {
                var confirm = new ContentDialog
                {
                    Title = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_UninstallConfirmTitle", "卸载 DLSS5 渲染链？"),
                    Content = string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_UninstallConfirmContent", "会删掉 {0} 下的加载链文件（d3d11.dll、scripts 等）。\n\n注意：被替换掉的 NVIDIA DLSS 库不会自动还原，需要跑一次游戏修复或重新部署。"), state.GameDir),
                    PrimaryButtonText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_UninstallConfirmPrimary", "确认卸载"),
                    CloseButtonText = _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_Cancel", "取消"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = App.MainWindow.Content.XamlRoot
                };

                if (await _windowManager.ShowDialogAsync(confirm) != ContentDialogResult.Primary)
                    return;
            }

            var result = await _dlss5.SetEnabledAsync(enable);

            _notifications.ShowNotification(enable ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationChainDeployed", "渲染链已部署") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationChainUninstalled", "渲染链已卸载"), result.Message,
                TimeSpan.FromSeconds(10));
        }
        finally
        {
            _dlss5Card.SwitchEnabled = true;
            RefreshCards();
        }
    }

    /// <summary>Mod 卡开关：启用 / 停用 Mod 加载（改 d3d11.asi 的文件名）。</summary>
    [RelayCommand]
    private async Task ToggleModAsync()
    {
        if (_modCard is null)
            return;

        var state = _dlss5.Detect();
        var enable = !state.ModLoaderActive;
        _modCard.SwitchEnabled = false;

        try
        {
            // 加载链没部署时，两个开关就是同时关着的状态。
            // 只是关：本来就是关的，直接回正；想开：顺手把加载链装上。
            if (!state.Deployed)
            {
                if (enable)
                    await AutoDeployAsync();

                return;
            }

            var ok = await _dlss5.SetModLoaderAsync(enable);

            _notifications.ShowNotification(enable ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationModEnabled", "Mod 已启用") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationModDisabled", "Mod 已停用"),
                ok ? _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationTakeEffectNextLaunch", "下次启动游戏生效") : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationRenameFailed", "改文件名失败，检查一下游戏目录的写入权限"), TimeSpan.FromSeconds(6));
        }
        finally
        {
            _modCard.SwitchEnabled = true;
            RefreshCards();
        }
    }

    [RelayCommand]
    private async Task OpenPluginsFolderAsync() => await OpenFolderAsync(PluginsFolderPath);

    private async Task OpenDlss5SetupAsync()
    {
        await _windowManager.ShowDialogAsync(new Dlss5SetupDialog(_dlss5));
        RefreshCards();
    }

    [RelayCommand]
    private void OpenDlss5Source() => _dependencies.OpenUrl(PluginDependencyService.KitRepoUrl);

    /// <summary>
    ///     GameBanana 商店卡主按钮：二开 —— 商店已融进主窗口侧栏「GameBanana」页，
    ///     这里直接导航，不再弹独立窗口（插件 exe 的激活通道也走同一条导航）。
    /// </summary>
    [RelayCommand]
    private void OpenGameBananaStore()
    {
        NavigateToGameBananaPage();
    }

    internal static void NavigateToGameBananaPage()
    {
        try
        {
            App.GetService<OMniX.WinUI.Contracts.Services.INavigationService>()
                .NavigateTo(typeof(ViewModels.GameBananaStoreVM).FullName!);
        }
        catch (Exception e)
        {
            Serilog.Log.Warning(e, "导航到 GameBanana 页失败");
        }
    }

    /// <summary>Mod 修复器卡主按钮：本地没有就下载最新版，已经有了就打开插件文件夹。</summary>
    [RelayCommand]
    private async Task FixerPrimaryAsync()
    {
        if (_fixerCard is null)
            return;

        if (ModFixerService.Instance.FindLocalExe() is not null)
        {
            await OpenFolderAsync(PluginsFolderPath);
            return;
        }

        await DownloadFixerAsync(_fixerCard);
    }

    private async Task DownloadFixerAsync(PluginCard card)
    {
        if (card.IsDownloading)
            return;

        card.IsDownloading = true;
        card.PrimaryEnabled = false;
        card.DownloadIndeterminate = true;
        card.DownloadPercent = 0;
        card.DownloadText = App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/HomePreset/Feature_Preparing", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/HomePreset/Feature_Preparing", "正在准备…"));

        var progress = new Progress<(double Percent, long Received, long Total)>(p =>
        {
            card.DownloadIndeterminate = p.Percent < 0;
            card.DownloadPercent = p.Percent < 0 ? 0 : p.Percent;
            card.DownloadText = p.Total > 0
                ? $"{p.Received / 1024.0 / 1024.0:F1} / {p.Total / 1024.0 / 1024.0:F1} MB"
                : _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DownloadInProgress", "下载中…");
        });

        try
        {
            var service = ModFixerService.Instance;
            var release = service.Latest ?? await service.GetLatestReleaseAsync();

            if (release is null)
            {
                _notifications.ShowNotification(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationFixerNoVersionTitle", "查不到修复器版本"),
                    _localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationFixerNoVersionBody", "GitHub 打不开或者网络不通。也可以自己下好丢进插件文件夹，效果一样。"), TimeSpan.FromSeconds(10));
                return;
            }

            var path = await service.DownloadAsync(release, progress);

            _notifications.ShowNotification(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationFixerReadyTitle", "修复器已就位"),
                string.Format(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationFixerReadyBody", "{0} 已放进插件文件夹，角色页点修复就会用它。"), Path.GetFileName(path)), TimeSpan.FromSeconds(8));
        }
        catch (Exception e)
        {
            _notifications.ShowNotification(_localizer.GetLocalizedStringOrDefault("/HomePreset/Feature_NotificationDownloadFailed", "下载失败"), e.Message, TimeSpan.FromSeconds(10));
        }
        finally
        {
            card.IsDownloading = false;
            card.PrimaryEnabled = true;
            card.DownloadIndeterminate = false;
            RefreshCards();
        }
    }

    [RelayCommand]
    private void OpenFixerSource() =>
        _dependencies.OpenUrl("https://github.com/Moonholder/Wuwa_Mod_Fixer/releases");

    [RelayCommand]
    private async Task OpenWwmiModsAsync()
    {
        var snapshot = _dependencies.Detect();
        var mods = Path.Combine(snapshot.WwmiRoot, "Mods");

        if (!Directory.Exists(mods))
        {
            await _windowManager.ShowDialogAsync(new PluginDependencyDialog(_dependencies));
            RefreshCards();
            return;
        }

        await OpenFolderAsync(mods);
    }

    [RelayCommand]
    private async Task OpenXxmiAsync()
    {
        var snapshot = _dependencies.Detect();

        if (!snapshot.XxmiReady)
        {
            await _windowManager.ShowDialogAsync(new PluginDependencyDialog(_dependencies));
            RefreshCards();
            return;
        }

        await OpenFolderAsync(snapshot.XxmiRoot);
    }

    private static async Task OpenFolderAsync(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(path);
            await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        catch (Exception)
        {
            // 打开文件夹失败时忽略
        }
    }
}

/// <summary>功能专区里的一张卡片。</summary>
public partial class PluginCard : ObservableObject
{
    // 二开：卡片是 new 出来的，不经过 DI，用 App.GetService 取 localizer。
    // 必须是 static —— C# 的字段初始值不能引用实例成员（CS0236），
    // 上面 FeatureAreaViewModel 那份是实例字段，这里的初始值用不了。
    private static readonly ILanguageLocalizer CardLocalizer = App.GetService<ILanguageLocalizer>();

    /// <summary>第三方插件的 manifest。内置卡片没有这个，靠它区分是不是扫出来的。</summary>
    public PluginManifest? Manifest { get; set; }

    public string Name { get; init; } = string.Empty;
    public string Glyph { get; init; } = "\uE8B7";

    /// <summary>
    ///     二开：工具自己的应用图标（XXMI / F6 / Timbre 的本体 logo）。
    ///     有图标就盖住中间的字形圆标，没有（未提取到）回退 Glyph。
    /// </summary>
    public ImageSource? AppIcon { get; init; }

    public Visibility AppIconVisibility => AppIcon is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility GlyphVisibility => AppIcon is null ? Visibility.Visible : Visibility.Collapsed;

    public Brush BadgeBackground { get; init; } = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
    public Brush BadgeForeground { get; init; } = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));

    /// <summary>二开：适用的游戏 Id（空 = 全局通用，所有游戏下都能用）。</summary>
    public IReadOnlyList<string> ScopeGameIds { get; set; } = [];

    /// <summary>功能分类 Key（对应 FeatureAreaViewModel.GroupDefinitions）。</summary>
    public string GroupKey { get; set; } = "other";

    /// <summary>适用范围徽章文案：鸣潮 / 全局通用 / 鸣潮 · 绝区零 …</summary>
    public string ScopeLabel { get; set; } = "全局通用";

    /// <summary>适用范围识别色（卡片左侧色条 + 徽章底色）。</summary>
    public Brush ScopeAccent { get; set; } = new SolidColorBrush(FeatureAreaViewModel.GlobalAccent);

    /// <summary>适用范围徽章的小圆点颜色（比色条更实一点）。</summary>
    public Brush ScopeBadgeBackground { get; set; } = new SolidColorBrush(Color.FromArgb(0x22, 0x8A, 0x93, 0xA6));

    /// <summary>是否全局通用（灰点 + 「全局通用」）。</summary>
    public bool IsGlobalScope { get; set; } = true;

    /// <summary>该卡是否适用于指定游戏（全局视图由 VM 统一放行）。</summary>
    public bool AppliesTo(string gameId) =>
        ScopeGameIds.Count == 0 || ScopeGameIds.Contains(gameId, StringComparer.OrdinalIgnoreCase);

    [ObservableProperty] private string _description = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBrush))]
    private bool _isAvailable;

    [ObservableProperty] private string _status = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrimaryOpacity))]
    private bool _primaryEnabled = true;

    [ObservableProperty] private string _primaryText = CardLocalizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DefaultPrimaryText", "打开");
    [ObservableProperty] private string _secondaryText = CardLocalizer.GetLocalizedStringOrDefault("/HomePreset/Feature_DetailsLabel", "详情");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SwitchVisibility))]
    private bool _switchVisible;

    [ObservableProperty] private bool _switchOn;
    [ObservableProperty] private bool _switchEnabled = true;
    [ObservableProperty] private string _switchToolTip = string.Empty;
    [ObservableProperty] private string _toggleText = CardLocalizer.GetLocalizedStringOrDefault("/HomePreset/Feature_ModToggleEnable", "启用");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadVisibility))]
    [NotifyPropertyChangedFor(nameof(DescriptionVisibility))]
    private bool _isDownloading;

    [ObservableProperty] private bool _downloadIndeterminate;
    [ObservableProperty] private double _downloadPercent;
    [ObservableProperty] private string _downloadText = string.Empty;

    // 用 set 而不是 init：扫出来的插件卡要先 new 再挂命令（命令闭包里要用卡片自己）
    public System.Windows.Input.ICommand? PrimaryCommand { get; set; }
    public System.Windows.Input.ICommand? SecondaryCommand { get; set; }
    public System.Windows.Input.ICommand? ToggleCommand { get; set; }

    public Brush StatusBrush => new SolidColorBrush(IsAvailable
        ? Color.FromArgb(0xFF, 0x5F, 0xC9, 0x7C)
        : Color.FromArgb(0xFF, 0x6B, 0x70, 0x7A));

    /// <summary>主按钮文字的不透明度：禁用时跟着变淡，不然红字看着还能点。</summary>
    public double PrimaryOpacity => PrimaryEnabled ? 1 : 0.38;

    /// <summary>下载中不显示描述，改显示进度条。</summary>
    public Visibility DownloadVisibility => IsDownloading ? Visibility.Visible : Visibility.Collapsed;

    public Visibility DescriptionVisibility => IsDownloading ? Visibility.Collapsed : Visibility.Visible;

    public Visibility SwitchVisibility => SwitchVisible ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
///     二开：功能分类组。分类标题 + 说明 + 数量 + 组内卡片，
///     让「渲染增强 / Mod 效果 / 在线商店」这类分组一眼分得开。
/// </summary>
public sealed class PluginGroup
{
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string CountText { get; init; } = "0";
    public ObservableCollection<PluginCard> Cards { get; } = new();
}

/// <summary>
///     功能专区顶部那一排游戏头像。点哪个就切换下面整片资源列表。
/// </summary>
public partial class GameAvatarItem : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string IconPath { get; init; } = string.Empty;

    /// <summary>二开：是不是当前筛选的游戏（头像栏高亮用）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionBorderBrush))]
    [NotifyPropertyChangedFor(nameof(SelectionBackground))]
    private bool _isSelected;

    public Brush SelectionBorderBrush => new SolidColorBrush(IsSelected
        ? Color.FromArgb(0xFF, 0xE5, 0x48, 0x4D)
        : Color.FromArgb(0x2A, 0x8A, 0x93, 0xA6));

    public Brush SelectionBackground => new SolidColorBrush(IsSelected
        ? Color.FromArgb(0x1C, 0xE5, 0x48, 0x4D)
        : Color.FromArgb(0x00, 0x00, 0x00, 0x00));

    /// <summary>头像图。XAML 不做 string → ImageSource 的转换，这里直接给图。</summary>
    public ImageSource? Icon { get; init; }

    /// <summary>内核有没有装到本机</summary>
    public bool IsInstalled { get; init; }

    /// <summary>是不是当前正在用的游戏</summary>
    public bool IsCurrent { get; init; }

    public double ItemOpacity => IsInstalled ? 1.0 : 0.45;

    public Visibility NotInstalledVisibility => IsInstalled ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>没有头像图的（比如「全局」那颗）就显示一个通用图标顶着。</summary>
    public Visibility FallbackIconVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;
}
