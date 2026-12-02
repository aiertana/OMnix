using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Polly.Timeout;
using OMniX.Core.Contracts.Services;
using OMniX.Core.GamesService;
using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.Services.GameBanana;
using OMniX.Core.Services.GameBanana.ApiModels;
using OMniX.Core.Services.GameBanana.Models;
using OMniX.WinUI.Helpers;
using OMniX.WinUI.Services.AppManagement;
using Serilog;

namespace OMniX.WinUI.ViewModels;

/// <summary>
///     GameBanana 商店：浏览 / 搜索当前游戏的 Mod，
///     选中后打开既有的「从 GameBanana 下载 Mod」窗口完成下载安装。
///     本页只负责逛，下载安装全部复用 GameBananaCoreService + ModPageVM 的现成链路。
///     二开：从功能专区的独立弹窗融进主窗口侧栏「GameBanana」页；
///     打开秒显上次缓存（Timbre 式：先渲染后刷新），插件未装时出下载引导。
/// </summary>
public partial class GameBananaStoreVM : ObservableRecipient
{
    private readonly ILogger _logger = Log.ForContext<GameBananaStoreVM>();
    private readonly GameBananaCoreService _gameBanana = App.GetService<GameBananaCoreService>();
    private readonly IGameService _gameService = App.GetService<IGameService>();
    private readonly IWindowManagerService _windowManager = App.GetService<IWindowManagerService>();

    /// <summary>GameBanana 的游戏编号。全部游戏都已确认并接入（12 月逐个在 GameBanana 上核对过）。</summary>
    /// <summary>
    ///     支持在线商店的游戏 → GameBanana 分区号（Generic_Game 过滤值）。
    ///     分区号逐个实测确认：WuWa=20357 / GI=8552 / ZZZ=19567 / HSR=18366 /
    ///     Endfield=21842 / Neverness=23012 / Promilia=26516。
    ///     key 必须与 GameCatalog 的 Id 一字不差 —— 曾经写成 Genshin/Honkai，
    ///     跟目录里的 GI/HSR 对不上，切到原神或崩铁时静默回退到鸣潮的商店，
    ///     看起来就像「这游戏没接入」。
    /// </summary>
    private static readonly Dictionary<string, int> GameIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WuWa"] = 20357,
        ["GI"] = 8552,
        ["ZZZ"] = 19567,
        ["HSR"] = 18366,
        ["Endfield"] = 21842,
        ["Neverness"] = 23012,
        ["Promilia"] = 26516,
    };

    /// <summary>商店顶部「随游戏切换」的选项：内部 key + GameBanana 分区号 + 中文名。</summary>
    public sealed record StoreGameOption(string Key, int BananaGameId, string DisplayName);

    /// <summary>商店当前浏览的游戏（与主程序「当前游戏」无关，纯浏览用）。</summary>
    [ObservableProperty]
    private StoreGameOption? _selectedStoreGame;

    // 二开：下拉框的选项集合。以前压根没绑 ItemsSource —— SelectedItem 塞进去的值
    // 不属于控件选项集合，WinUI 直接拒绝并经 TwoWay 把 SelectedStoreGame 写回 null，
    // 于是 gameId 恒为 0，页面永远停在「暂未支持 …（缺 GameBanana 游戏 Id）」。
    public ObservableCollection<StoreGameOption> StoreGames { get; } = new(
        GameIds.Keys.Select(k => new StoreGameOption(k, GameIds[k], GameCatalog.DisplayName(k))));

    /// <summary>「本周最受欢迎」区块。打开页面后台加载，外网慢时不阻塞列表。</summary>
    public ObservableCollection<StoreModCardVm> WeeklyPopular { get; } = new();

    [ObservableProperty] private bool _isWeeklyLoading;

    /// <summary>周榜没拉到数据就整块隐藏，不占列表空间。</summary>
    public Microsoft.UI.Xaml.Visibility WeeklyVisibility =>
        WeeklyPopular.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility WeeklyLoadingVisibility =>
        IsWeeklyLoading ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnIsWeeklyLoadingChanged(bool value) => OnPropertyChanged(nameof(WeeklyLoadingVisibility));

    // 二开：首页大 banner（官网那种整幅大图轮播）。数据复用月榜前 5 条。
    public ObservableCollection<StoreModCardVm> BannerItems { get; } = new();

    public Microsoft.UI.Xaml.Visibility BannerVisibility =>
        BannerItems.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    // 二开：分区总数（「查看全部 N」的 N，来自 _aMetadata._nRecordCount）
    private int _newTotal;
    private int _monthlyTotal;
    private int _downloadTotal;

    public string NewTotalText => _newTotal > 0 ? $"查看全部 {_newTotal}" : "查看全部";

    public string MonthlyTotalText => _monthlyTotal > 0 ? $"查看全部 {_monthlyTotal}" : "查看全部";

    public string DownloadTotalText => _downloadTotal > 0 ? $"查看全部 {_downloadTotal}" : "查看全部";

    // 二开：首页分区 —— 本周新增 / 本月最受欢迎 / 下载最多。
    // 排序值直接用 Mod/Index 的 _sSort（Generic_LatestModified / Generic_MostLiked /
    // Generic_MostDownloaded，curl 实测有效），走 SearchModsAsync 的 30 分钟快照秒开。
    public ObservableCollection<StoreModCardVm> NewThisWeek { get; } = new();

    public ObservableCollection<StoreModCardVm> MonthlyPopular { get; } = new();

    public ObservableCollection<StoreModCardVm> MostDownloaded { get; } = new();

    [ObservableProperty] private bool _isNewLoading;

    [ObservableProperty] private bool _isMonthlyLoading;

    [ObservableProperty] private bool _isDownloadLoading;

    public Microsoft.UI.Xaml.Visibility NewVisibility =>
        NewThisWeek.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility MonthlyVisibility =>
        MonthlyPopular.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility DownloadVisibility =>
        MostDownloaded.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility NewLoadingVisibility =>
        IsNewLoading ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility MonthlyLoadingVisibility =>
        IsMonthlyLoading ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility DownloadLoadingVisibility =>
        IsDownloadLoading ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnIsNewLoadingChanged(bool value) => OnPropertyChanged(nameof(NewLoadingVisibility));

    partial void OnIsMonthlyLoadingChanged(bool value) => OnPropertyChanged(nameof(MonthlyLoadingVisibility));

    partial void OnIsDownloadLoadingChanged(bool value) => OnPropertyChanged(nameof(DownloadLoadingVisibility));

    private const int PerPage = 24;
    private int _page = 1;
    private bool _hasMore = true;
    private string? _lastQuery;
    private string? _lastSort;

    public ObservableCollection<StoreModCardVm> Results { get; } = new();
    public ObservableCollection<CharacterOptionVm> Characters { get; } = new();
    public ObservableCollection<CategoryOptionVm> RootCategories { get; } = new();
    public ObservableCollection<CategoryOptionVm> SubCategories { get; } = new();

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private int _selectedSortIndex;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasMoreItems;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private CategoryOptionVm? _selectedRootCategory;
    [ObservableProperty] private CategoryOptionVm? _selectedSubCategory;
    [ObservableProperty] private bool _hasSubCategories;

    partial void OnSelectedSubCategoryChanged(CategoryOptionVm? value) =>
        OnPropertyChanged(nameof(SelectedSubCategoryLabel));

    /// <summary>角色按钮上显示的当前选择（未选时只显示「角色」）。</summary>
    public string SelectedSubCategoryLabel =>
        SelectedSubCategory is null ? "角色" : $"角色: {SelectedSubCategory.DisplayName}";

    /// <summary>角色选择面板的筛选词（网页版「筛选...」输入框）。</summary>
    [ObservableProperty] private string _subCategoryFilter = string.Empty;

    // ==================== 二开：插件安装态 / 引导页 ====================

    /// <summary>插件是否已安装（GamesData\Plugins\GameBananaStore 有 plugin.json）。</summary>
    [ObservableProperty] private bool _isPluginInstalled = true;

    /// <summary>引导页下载进度（0-100，下载中 &gt; 0）。</summary>
    [ObservableProperty] private int _pluginDownloadPercent;

    /// <summary>引导页是否正在下载。</summary>
    public bool IsDownloadingPlugin => PluginDownloadPercent is > 0 and < 100;

    /// <summary>下载中禁用「从 GitHub 下载安装」按钮。</summary>
    public bool DownloadButtonEnabled => !IsDownloadingPlugin;

    partial void OnPluginDownloadPercentChanged(int value)
    {
        OnPropertyChanged(nameof(IsDownloadingPlugin));
        OnPropertyChanged(nameof(DownloadButtonEnabled));
    }

    /// <summary>插件装好 = 商店视图，没装 = 下载引导视图。</summary>
    public Microsoft.UI.Xaml.Visibility StoreVisibility =>
        IsPluginInstalled ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility PluginSetupVisibility =>
        IsPluginInstalled ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>下载进度条只在下载中显示。</summary>
    public Microsoft.UI.Xaml.Visibility DownloadingVisibility =>
        IsDownloadingPlugin ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnIsPluginInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(StoreVisibility));
        OnPropertyChanged(nameof(PluginSetupVisibility));
    }

    /// <summary>GitHub 上官方插件库的 GameBanana 插件包（与功能专区下载源一致）。</summary>
    private const string PluginZipUrl =
        "https://raw.githubusercontent.com/aiertana/omnix-plugins/main/GameBananaStore/GameBananaStore-plugin.zip";

    /// <summary>角色选择面板里显示的（过滤后）列表。</summary>
    public ObservableCollection<CategoryOptionVm> FilteredSubCategories { get; } = new();

    /// <summary>当前一级下的全部子分类（过滤数据源）。</summary>
    private readonly List<CategoryOptionVm> _allSubCategories = new();

    /// <summary>加载代次：搜索条件变化时 +1，过期结果（旧代次）直接丢弃，防并发写串。</summary>
    private int _loadGeneration;

    partial void OnSubCategoryFilterChanged(string value) => RebuildFilteredSubCategories();

    private void RebuildFilteredSubCategories()
    {
        FilteredSubCategories.Clear();
        var filter = SubCategoryFilter?.Trim() ?? "";
        IEnumerable<CategoryOptionVm> query = _allSubCategories;
        if (filter.Length > 0)
        {
            query = query.Where(c => c.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var c in query)
        {
            FilteredSubCategories.Add(c);
        }
    }

    /// <summary>
    ///     点一级分类 pill（全部 Mod / 皮肤 / …）：互斥选中、预载二级角色列表，
    ///     然后重刷列表。子分类加载是异步的，所以搜索放在它完成后。
    /// </summary>
    [RelayCommand]
    private async Task SelectRootCategoryAsync(CategoryOptionVm? root)
    {
        if (root is null || root == SelectedRootCategory)
        {
            return;
        }

        foreach (var c in RootCategories)
        {
            c.IsSelected = c == root;
        }

        SelectedRootCategory = root;
        SelectedSubCategory = null;

        _allSubCategories.Clear();
        SubCategories.Clear();
        HasSubCategories = false;
        SubCategoryFilter = string.Empty;

        if (root.Id is { } rootId)
        {
            try
            {
                var subs = await _gameBanana.GetSubCategoriesAsync(rootId).ConfigureAwait(true);
                if (subs.Count > 0)
                {
                    // 首项「全部」= 该根分类整体，后面才是各角色
                    var allItem = new CategoryOptionVm("全部", new GbCategoryItem(rootId, root.DisplayName), isSelected: true);
                    _allSubCategories.Add(allItem);
                    SubCategories.Add(allItem);
                    foreach (var sub in subs)
                    {
                        var vm = new CategoryOptionVm(sub.Name, sub);
                        _allSubCategories.Add(vm);
                        SubCategories.Add(vm);
                    }

                    HasSubCategories = true;
                    SelectedSubCategory = allItem;
                    RebuildFilteredSubCategories();
                }
            }
            catch (Exception e)
            {
                _logger.Warning(e, "商店加载子分类失败");
            }
        }

        // 无子分类的一级（Other/Misc、UI）也要刷新列表
        SearchCommand.Execute(null);
    }

    /// <summary>角色面板里点了一个角色：互斥选中并重刷。</summary>
    [RelayCommand]
    private void SelectSubCategory(CategoryOptionVm? sub)
    {
        if (sub is null)
        {
            return;
        }

        foreach (var c in SubCategories)
        {
            c.IsSelected = c == sub;
        }

        SelectedSubCategory = sub;
        SearchCommand.Execute(null);
    }

    /// <summary>顶部角色面板对应的根分类 Id（Skins），面板打开时懒加载其子分类。</summary>
    private int? _pickerRootCategoryId;

    /// <summary>名字规范化：去空格/连字符/下划线 + 小写，用于角色中英名匹配。</summary>
    private static string NormalizeName(string name) =>
        name.Replace(" ", "").Replace("-", "").Replace("_", "").ToLowerInvariant();

    /// <summary>
    ///     打开顶部角色面板前确保数据已就绪：面板数据独立于 pill 二级，
    ///     首次打开时按 Skins 根分类拉一次子分类（失败静默，面板为空列表）。
    /// </summary>
    [RelayCommand]
    private async Task EnsureCharacterPickerAsync()
    {
        if (_allSubCategories.Count > 0)
        {
            return;
        }

        var skinsRoot = RootCategories.FirstOrDefault(
            c => c.DisplayName.Equals("Skins", StringComparison.OrdinalIgnoreCase));
        if (skinsRoot?.Id is not { } rootId)
        {
            return;
        }

        _pickerRootCategoryId = rootId;
        try
        {
            var subs = await _gameBanana.GetSubCategoriesAsync(rootId).ConfigureAwait(true);
            _allSubCategories.Clear();
            SubCategories.Clear();
            // 首项「全部」= Skins 整体
            _allSubCategories.Add(new CategoryOptionVm("全部", new GbCategoryItem(rootId, skinsRoot.DisplayName)));
            foreach (var sub in subs)
            {
                _allSubCategories.Add(new CategoryOptionVm(sub.Name, sub));
            }

            RebuildFilteredSubCategories();
            RebuildPillItems();
        }
        catch (Exception e)
        {
            _logger.Warning(e, "角色面板加载子分类失败");
        }
    }

    /// <summary>
    ///     顶部角色面板里选中一个角色：同步 pill 行选中态 + 切 Skins + 搜索。
    /// </summary>
    public void SelectCharacterFromPicker(CategoryOptionVm sub)
    {
        // 面板里的角色项与 PillItems 是同一实例（面板数据喂给 pill 行）
        SelectPillItem(PillItems.FirstOrDefault(p => p == sub) ?? sub);
    }

    /// <summary>x:Bind 在 Window 根上不支持带 Converter，可见性直接给现成的。</summary>
    public Microsoft.UI.Xaml.Visibility LoadMoreVisibility =>
        HasMoreItems ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>二级分类下拉的可见性（仅「皮肤」这类有子分类的一级才显示）。</summary>
    public Microsoft.UI.Xaml.Visibility SubCategoriesVisibility =>
        HasSubCategories ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnHasMoreItemsChanged(bool value) =>
        OnPropertyChanged(nameof(LoadMoreVisibility));

    partial void OnHasSubCategoriesChanged(bool value) =>
        OnPropertyChanged(nameof(SubCategoriesVisibility));
    [ObservableProperty] private CharacterOptionVm? _selectedCharacter;
    [ObservableProperty] private string _gameName = GameContext.Current.FallbackName;

    public GameBananaStoreVM()
    {
        LoadCharacters();
        WeeklyPopular.CollectionChanged += (_, _) => OnPropertyChanged(nameof(WeeklyVisibility));
        BannerItems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(BannerVisibility));
        NewThisWeek.CollectionChanged += (_, _) => OnPropertyChanged(nameof(NewVisibility));
        MonthlyPopular.CollectionChanged += (_, _) => OnPropertyChanged(nameof(MonthlyVisibility));
        MostDownloaded.CollectionChanged += (_, _) => OnPropertyChanged(nameof(DownloadVisibility));
    }

    /// <summary>VM 已加载的商店游戏 key（页面切回时判断列表是否仍有效）。</summary>
    private string? _loadedStoreKey;

    /// <summary>
    ///     页面每次进入都调：插件没装就停在引导页；装了则秒显上次缓存再后台刷新。
    ///     商店游戏（二开「随游戏切换」）：上次会话优先，否则跟随主程序当前游戏
    ///     （有 GameBanana 分区才行），再不行取第一个。
    /// </summary>
    public async Task InitializeAsync()
    {
        RefreshPluginState();
        _logger.Information("GB商店 初始化: 插件已装={A}，当前游戏={G}，已选商店={S}", IsPluginInstalled, GameContext.Current.Id, SelectedStoreGame?.Key);

        if (!IsPluginInstalled)
        {
            StatusText = "未安装 GameBanana 插件，先点下方按钮从 GitHub 下载";
            return;
        }

        if (SelectedStoreGame is not null && _loadedStoreKey == SelectedStoreGame.Key && Results.Count > 0)
        {
            // 内存里还有上次的列表：直接后台刷新，UI 不动
            var generation = ++_loadGeneration;
            _ = RefreshFirstPageAsync(generation);
            _ = LoadStoreSectionsAsync(generation);
            return;
        }

        var sessionKey = LoadSessionSnapshot()?.StoreGameKey;
        var targetKey = sessionKey is not null && GameIds.ContainsKey(sessionKey)
            ? sessionKey
            : GameIds.ContainsKey(GameContext.Current.Id)
                ? GameContext.Current.Id
                : GameIds.Keys.First();
        var target = ResolveStoreGame(targetKey);

        if (SelectedStoreGame is not null && SelectedStoreGame.Key == target.Key)
        {
            // 之前加载失败留下的半状态：重走一遍完整加载（不触发 OnChanged）
            await LoadStoreGameAsync(target).ConfigureAwait(true);
        }
        else
        {
            // 赋值触发 OnSelectedStoreGameChanged → LoadStoreGameAsync
            SelectedStoreGame = target;
        }
    }

    private StoreGameOption ResolveStoreGame(string key) =>
        new(key, GameIds[key], GameCatalog.DisplayName(key));

    partial void OnSelectedStoreGameChanged(StoreGameOption? value)
    {
        // null 只出现在初始反序列化路径；已加载同一游戏时不重复加载
        if (value is null || (value.Key == _loadedStoreKey && Results.Count > 0))
        {
            return;
        }

        _loadedStoreKey = value.Key;
        _ = LoadStoreGameAsync(value);
    }

    /// <summary>
    ///     切换商店游戏 / 首次进入的完整加载：重置 → 分类 → 会话恢复或默认流程 → 周榜。
    /// </summary>
    private async Task LoadStoreGameAsync(StoreGameOption storeGame)
    {
        // 二开：整个加载包进 try/catch。这里是从 OnSelectedStoreGameChanged 的
        // `_ = LoadStoreGameAsync(...)` 火忘调用的，一旦抛异常连个响都没有 ——
        // 界面停在空下拉、空白列表，日志一个字不留，排查时只能干瞪眼。
        try
        {
            _logger.Information("GB商店 开始加载 {K}（分区 {Id}）", storeGame.Key, storeGame.BananaGameId);
            ResetBrowse();
            GameName = storeGame.DisplayName;
            LoadCharacters();

            await LoadCategoriesAsync().ConfigureAwait(true);
        await EnsureCharacterPickerAsync().ConfigureAwait(true);
        RebuildPillItems();

        var session = LoadSessionSnapshot();
        if (session is not null && session.StoreGameKey == storeGame.Key && RestoreFromSession(session))
        {
            _ = RefreshFirstPageAsync(_loadGeneration);
            _ = LoadStoreSectionsAsync(_loadGeneration);
            return;
        }

        // 自动定位到「安装到角色」选中的角色 —— 只在商店游戏 = 主程序当前游戏时有意义
        var defaultCharacter = SelectedCharacter?.Moddable;
        if (defaultCharacter is not null && storeGame.Key == GameContext.Current.Id)
        {
            var englishName = defaultCharacter is ICharacter character
                ? character.InternalName.ToString()
                : defaultCharacter.ModFilesName;
            var normalized = NormalizeName(englishName);
            var match = PillItems.FirstOrDefault(p =>
                p.Id is not null && p.Id != _pickerRootCategoryId &&
                NormalizeName(p.DisplayName) == normalized);
            if (match is not null)
            {
                SelectPillItem(match);
                _ = LoadStoreSectionsAsync(_loadGeneration);
                return;
            }
        }

        await SearchAsync().ConfigureAwait(true);
            _ = LoadStoreSectionsAsync(_loadGeneration);
        }
        catch (Exception e)
        {
            _logger.Error(e, "GB商店 加载 {K} 失败", storeGame.Key);
            StatusText = "商店加载失败：" + e.Message;
        }
    }

    /// <summary>
    ///     二开：「本周最受欢迎」—— 外网慢，放后台拉（Core 侧有 30 分钟快照，
    ///     打开页面先显示上次那份，不阻塞列表）。
    /// </summary>
    private async Task LoadWeeklyPopularAsync(int generation)
    {
        if (SelectedStoreGame is null)
        {
            return;
        }

        IsWeeklyLoading = true;
        try
        {
            var records = await _gameBanana
                .GetWeeklyPopularAsync(SelectedStoreGame.BananaGameId)
                .ConfigureAwait(true);

            if (generation != _loadGeneration)
            {
                return;
            }

            WeeklyPopular.Clear();
            foreach (var record in records)
            {
                WeeklyPopular.Add(new StoreModCardVm(record));
            }
        }
        catch (Exception e)
        {
            _logger.Debug(e, "GameBanana 周榜加载失败");
        }
        finally
        {
            IsWeeklyLoading = false;
        }
        }

        /// <summary>
        ///     二开：首页分区统一入口（周榜 + 本周新增 / 本月最受欢迎 / 下载最多）。
        ///     全部后台并行，谁先回来谁先显示，互不阻塞。
        /// </summary>
        private async Task LoadStoreSectionsAsync(int generation)
        {
            _ = LoadBannerAsync(generation);
            _ = LoadWeeklyPopularAsync(generation);
            _ = LoadRankedSectionAsync(generation, "Generic_LatestModified", NewThisWeek, "本周新增", () => IsNewLoading = true, v => IsNewLoading = v, total =>
            {
                _newTotal = total;
                OnPropertyChanged(nameof(NewTotalText));
            });
            _ = LoadRankedSectionAsync(generation, "Generic_MostLiked", MonthlyPopular, "本月最受欢迎", () => IsMonthlyLoading = true, v => IsMonthlyLoading = v, total =>
            {
                _monthlyTotal = total;
                OnPropertyChanged(nameof(MonthlyTotalText));
            });
            _ = LoadRankedSectionAsync(generation, "Generic_MostDownloaded", MostDownloaded, "下载最多", () => IsDownloadLoading = true, v => IsDownloadLoading = v, total =>
            {
                _downloadTotal = total;
                OnPropertyChanged(nameof(DownloadTotalText));
            });
            await Task.CompletedTask.ConfigureAwait(true);
        }

        /// <summary>顶部大 banner：拉月榜前 5 条（快照秒开），FlipView 手动左右切。</summary>
        private async Task LoadBannerAsync(int generation)
        {
            if (SelectedStoreGame is null)
            {
                return;
            }

            try
            {
                var result = await _gameBanana
                    .SearchModsAsync(SelectedStoreGame.BananaGameId, null, 1, 5, "Generic_MostLiked", null)
                    .ConfigureAwait(true);

                if (generation != _loadGeneration)
                {
                    return;
                }

                BannerItems.Clear();
                if (result?.Records is not null)
                {
                    foreach (var record in result.Records)
                    {
                        BannerItems.Add(new StoreModCardVm(record));
                    }
                }
            }
            catch (Exception e)
            {
                _logger.Debug(e, "GameBanana banner 加载失败");
            }
        }

        /// <summary>按 GameBanana 排序值拉一页前 12 条，装进指定分区（带 30 分钟快照）。</summary>
        private async Task LoadRankedSectionAsync(
            int generation, string sort, ObservableCollection<StoreModCardVm> target,
            string label, Action setBusy, Action<bool> clearBusy, Action<int> setTotal)
        {
            if (SelectedStoreGame is null)
            {
                return;
            }

            setBusy();
            try
            {
                var result = await _gameBanana
                    .SearchModsAsync(SelectedStoreGame.BananaGameId, null, 1, 12, sort, null)
                    .ConfigureAwait(true);

                if (generation != _loadGeneration)
                {
                    return;
                }

                target.Clear();
                if (result?.Records is not null)
                {
                    foreach (var record in result.Records)
                    {
                        target.Add(new StoreModCardVm(record));
                    }
                }

                setTotal(result?.Metadata?.RecordCount ?? 0);
            }
            catch (Exception e)
            {
                _logger.Debug(e, "GameBanana {Label} 分区加载失败", label);
            }
            finally
            {
                clearBusy(false);
            }
        }

        /// <summary>
        ///     「查看全部」：清掉分类和关键词，把主列表切到该分区的排序上重新搜。
        ///     sortIndex 对应 Sorts 数组下标：1=最近更新（本周新增）2=下载最多 3=最多点赞（本月最受欢迎）。
        /// </summary>
        [RelayCommand]
        private async Task ViewAllSectionAsync(string sortIndex)
        {
        if (!int.TryParse(sortIndex, out var index) || index < 0 || index >= Sorts.Length)
        {
            return;
        }

        SearchText = string.Empty;
        SelectedRootCategory = null;
        SelectedSubCategory = null;
        SelectedCharacter = null;
        SelectedSortIndex = index;
        _page = 1;
        _hasMore = true;
        Results.Clear();
        var generation = ++_loadGeneration;
        await LoadPageAsync(generation).ConfigureAwait(true);
        }

    /// <summary>切换商店游戏 / 重新初始化时清干净所有浏览状态。</summary>
    private void ResetBrowse()
    {
        _page = 1;
        _hasMore = true;
        _lastQuery = null;
        _lastSort = null;
        _loadGeneration++;
        _pickerRootCategoryId = null;
        Results.Clear();
        WeeklyPopular.Clear();
        BannerItems.Clear();
        NewThisWeek.Clear();
        MonthlyPopular.Clear();
        MostDownloaded.Clear();
        _newTotal = 0;
        _monthlyTotal = 0;
        _downloadTotal = 0;
        OnPropertyChanged(nameof(NewTotalText));
        OnPropertyChanged(nameof(MonthlyTotalText));
        OnPropertyChanged(nameof(DownloadTotalText));
        PillItems.Clear();
        RootCategories.Clear();
        SubCategories.Clear();
        FilteredSubCategories.Clear();
        _allSubCategories.Clear();
        SearchText = string.Empty;
        SelectedSortIndex = 0;
        SelectedRootCategory = null;
        SelectedSubCategory = null;
        SelectedCharacter = null;
        HasSubCategories = false;
        SubCategoryFilter = string.Empty;
        StatusText = string.Empty;
    }

    /// <summary>
    ///     pill 行内容（横向角色列表）：「全部 Mod」+ 全部角色 + Other/Misc + UI。
    ///     角色项来自面板数据（EnsureCharacterPickerAsync 预载），
    ///     Other/Misc 与 UI 直接复用 RootCategories 实例以保持选中联动。
    /// </summary>
    public ObservableCollection<CategoryOptionVm> PillItems { get; } = new();

    private void RebuildPillItems()
    {
        var selectedId = PillItems.FirstOrDefault(p => p.IsSelected)?.Id;
        PillItems.Clear();

        var allModsItem = new CategoryOptionVm("全部 Mod", null, isSelected: selectedId is null);
        PillItems.Add(allModsItem);
        foreach (var sub in _allSubCategories)
        {
            // 跳过面板首项「全部」(Skins 整体)，pill 行用「全部 Mod」兜底全量
            PillItems.Add(sub);
        }

        foreach (var root in RootCategories.Where(r =>
                     r.Id is not null && r.Id != _pickerRootCategoryId))
        {
            PillItems.Add(root);
        }
    }

    /// <summary>
    ///     pill 行点击：全部 Mod → 按游戏浏览；角色 → Skins + 该角色；
    ///     Other/Misc、UI → 对应根分类。统一维护两组集合的选中态。
    /// </summary>
    public void SelectPillItem(CategoryOptionVm? item)
    {
        if (item is null)
        {
            return;
        }

        var skinsRoot = _pickerRootCategoryId is { } rootId
            ? RootCategories.FirstOrDefault(c => c.Id == rootId)
            : null;
        var isRootCategory = RootCategories.Contains(item);

        CategoryOptionVm? rootSelection;
        CategoryOptionVm? subSelection = null;

        if (item.Id is null)
        {
            rootSelection = RootCategories.FirstOrDefault(c => c.Id is null);
        }
        else if (isRootCategory)
        {
            rootSelection = item;
        }
        else
        {
            rootSelection = skinsRoot;
            subSelection = item;
        }

        foreach (var c in PillItems)
        {
            c.IsSelected = c == item;
        }

        foreach (var c in RootCategories)
        {
            c.IsSelected = c == rootSelection;
        }

        SelectedRootCategory = rootSelection;
        SelectedSubCategory = subSelection;
        SearchCommand.Execute(null);
    }

    /// <summary>一级分类：「全部 Mod」+ 根分类（皮肤 / Other / UI）。选中「皮肤」时二级出角色列表。</summary>
    private async Task LoadCategoriesAsync()
    {
        if (SelectedStoreGame is null)
        {
            return;
        }

        var gameId = SelectedStoreGame.BananaGameId;

        try
        {
            var rootCats = await _gameBanana.GetRootCategoriesAsync(gameId).ConfigureAwait(true);

            RootCategories.Clear();
            var allItem = new CategoryOptionVm("全部 Mod", null, isSelected: true);
            RootCategories.Add(allItem);
            foreach (var root in rootCats)
            {
                RootCategories.Add(new CategoryOptionVm(root.Name, root));
            }

            SelectedRootCategory = allItem;
            SubCategories.Clear();
            HasSubCategories = false;
        }
        catch (Exception e)
        {
            _logger.Warning(e, "商店加载分类失败");
        }
    }

    /// <summary>排序下拉的下标 → apiv11 的 _sSort。0 是默认（最新发布动态）。</summary>
    private static readonly string[] Sorts = ["", "Generic_LatestModified", "Generic_MostDownloaded", "Generic_MostLiked"];

    public void LoadCharacters()
    {
        Characters.Clear();

        try
        {
            var category = _gameService.GetCategories()
                .FirstOrDefault(c => c.ModCategory == ModCategory.Character);
            if (category is null)
            {
                return;
            }

            foreach (var moddable in _gameService.GetModdableObjects(category, GetOnly.Both)
                         .OrderBy(c => c.DisplayName, StringComparer.CurrentCulture))
            {
                Characters.Add(new CharacterOptionVm(moddable.DisplayName, moddable));
            }

            SelectedCharacter ??= Characters.FirstOrDefault();
        }
        catch (Exception e)
        {
            _logger.Warning(e, "商店加载角色列表失败");
        }
    }

    /// <summary>当前搜索条件（商店游戏 / 关键词 / 排序 / 分类）。换算集中一处，秒显与刷新共用。</summary>
    private (int GameId, string? Query, string? Sort, int? CategoryId) BuildRequest()
    {
        if (SelectedStoreGame is null)
        {
            return (0, null, null, null);
        }

        var query = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        var sort = SelectedSortIndex > 0 ? Sorts[SelectedSortIndex] : null;
        // 分类优先：二级（角色）> 一级（皮肤等）；有关键词时才忽略分类走全局搜索
        var categoryId = query is null
            ? (SelectedSubCategory?.Id ?? SelectedRootCategory?.Id)
            : null;

        return (SelectedStoreGame.BananaGameId, query, sort, categoryId);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        _page = 1;
        _hasMore = true;
        Results.Clear();
        var generation = ++_loadGeneration;
        await LoadPageAsync(generation).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!_hasMore || IsLoading)
        {
            return;
        }

        _page++;
        await LoadPageAsync(_loadGeneration).ConfigureAwait(true);
    }

    private async Task LoadPageAsync(int generation)
    {
        var (gameId, query, sort, categoryId) = BuildRequest();
        if (gameId == 0)
        {
            StatusText = $"暂未支持 {GameName} 的在线商店（缺 GameBanana 游戏 Id）";
            return;
        }

        IsLoading = true;
        StatusText = "加载中…";
        _lastQuery = query;
        _lastSort = sort;

        try
        {
            var result = await _gameBanana
                .SearchModsAsync(gameId, query, _page, PerPage, sort, categoryId)
                .ConfigureAwait(true);

            // 搜索条件又变了 → 这页是过期结果，丢弃
            if (generation != _loadGeneration)
            {
                return;
            }

            if (result is null)
            {
                StatusText = "GameBanana 没有返回数据";
                _hasMore = false;
                return;
            }

            foreach (var record in result.Records.Where(r => r.ModelName == "Mod" && r.Id > 0))
            {
                Results.Add(new StoreModCardVm(record));
            }

            // Mod/Index 不给总页数，但给总记录数；搜索接口反过来。两种都兜住。
            var recordCount = result.Metadata?.RecordCount ?? 0;
            var totalPages = result.Metadata?.TotalPages ?? 0;
            if (totalPages > 0)
            {
                _hasMore = _page < totalPages;
            }
            else if (recordCount > 0)
            {
                _hasMore = Results.Count < recordCount;
            }
            else
            {
                _hasMore = result.Records.Count >= PerPage;
            }

            HasMoreItems = _hasMore;
            StatusText = Results.Count == 0
                ? "没有找到相关 Mod"
                : recordCount > 0
                    ? $"共 {recordCount} 个，已加载 {Results.Count} 个"
                    : $"共 {Results.Count} 个";

            SaveSessionSnapshot(query, sort, categoryId);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "GameBanana 搜索失败");

            // 区分网络不通和其它错误，给用户能落地的指引而不是干转
            StatusText = e switch
            {
                TaskCanceledException or TimeoutRejectedException =>
                    "GameBanana 连接超时——加速器没开或节点失效？右上角代理设置里可测试连接",
                HttpRequestException =>
                    "GameBanana 连接失败——检查加速器/代理设置（右上角代理图标 → 测试连接）",
                _ => $"加载失败：{e.Message}"
            };
            _hasMore = false;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    ///     二开：后台刷新第一页（秒显缓存之后调）。成功就替换第一页内容，
    ///     失败（断网）保持缓存不动 —— 这就是「打开很快显示」的另一半。
    /// </summary>
    private async Task RefreshFirstPageAsync(int generation)
    {
        var (gameId, query, sort, categoryId) = BuildRequest();
        if (gameId == 0 || Results.Count == 0)
        {
            return;
        }

        try
        {
            var fresh = await _gameBanana
                .SearchModsAsync(gameId, query, 1, PerPage, sort, categoryId)
                .ConfigureAwait(true);

            if (generation != _loadGeneration || fresh is null)
            {
                return;
            }

            var records = fresh.Records.Where(r => r.ModelName == "Mod" && r.Id > 0).ToList();
            var replaceCount = Math.Min(Results.Count, PerPage);
            for (var i = 0; i < replaceCount; i++)
            {
                if (i < records.Count)
                {
                    Results[i] = new StoreModCardVm(records[i]);
                }
            }

            for (var i = replaceCount; i < records.Count; i++)
            {
                Results.Add(new StoreModCardVm(records[i]));
            }

            StatusText = $"已更新到最新（共 {Results.Count} 个）";
            SaveSessionSnapshot(query, sort, categoryId);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "GameBanana 后台刷新失败（保留缓存显示）");
            StatusText = "网络不稳，正在显示上次缓存；点「搜索」可重试";
        }
    }

    // ==================== 二开：会话快照（打开秒显的依据） ====================

    /// <summary>上次浏览状态的落盘形态。恢复时按它读回各页磁盘快照。</summary>
    private sealed record SessionSnapshot(
        string StoreGameKey, string? Query, int SortIndex, int? RootCategoryId, int? SubCategoryId, int LoadedPages);

    private static readonly string SessionSnapshotPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OMniX", "GameBananaStore", "last_session.json");

    private void SaveSessionSnapshot(string? query, string? sort, int? categoryId)
    {
        try
        {
            if (SelectedStoreGame is null)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(SessionSnapshotPath)!);
            var snapshot = new SessionSnapshot(
                SelectedStoreGame.Key, query, SelectedSortIndex,
                SelectedRootCategory?.Id, SelectedSubCategory?.Id, _page);
            File.WriteAllText(SessionSnapshotPath, JsonSerializer.Serialize(snapshot));
        }
        catch (Exception e)
        {
            _logger.Debug(e, "GameBanana 会话快照写入失败");
        }
    }

    private SessionSnapshot? LoadSessionSnapshot()
    {
        try
        {
            return File.Exists(SessionSnapshotPath)
                ? JsonSerializer.Deserialize<SessionSnapshot>(File.ReadAllText(SessionSnapshotPath))
                : null;
        }
        catch (Exception e)
        {
            _logger.Debug(e, "GameBanana 会话快照读取失败");
            return null;
        }
    }

    /// <summary>
    ///     按上次会话恢复浏览状态并从磁盘快照秒显（全程不联网）。
    ///     分类对不上返回 false，走默认流程。
    /// </summary>
    private bool RestoreFromSession(SessionSnapshot session)
    {
        if (session.LoadedPages <= 0)
        {
            return false;
        }

        SearchText = session.Query ?? string.Empty;
        SelectedSortIndex = session.SortIndex;

        // 静默恢复分类选中：不能走 SelectPillItem，那会触发网络搜索
        var restoredAny = false;
        if (session.RootCategoryId is { } rootId)
        {
            var root = RootCategories.FirstOrDefault(c => c.Id == rootId);
            if (root is not null)
            {
                foreach (var c in RootCategories)
                {
                    c.IsSelected = c == root;
                }
                SelectedRootCategory = root;
                restoredAny = true;
            }
        }

        if (session.SubCategoryId is { } subId && _allSubCategories.Count > 0)
        {
            var sub = _allSubCategories.FirstOrDefault(c => c.Id == subId);
            if (sub is not null)
            {
                foreach (var c in SubCategories)
                {
                    c.IsSelected = c == sub;
                }
                SelectedSubCategory = sub;

                var pill = PillItems.FirstOrDefault(p => p == sub);
                if (pill is not null)
                {
                    foreach (var c in PillItems)
                    {
                        c.IsSelected = c == pill;
                    }
                }
                restoredAny = true;
            }
        }

        if (!restoredAny && (session.RootCategoryId is not null || session.SubCategoryId is not null))
        {
            return false;
        }

        var (gameId, query, sort, categoryId) = BuildRequest();
        if (gameId == 0)
        {
            return false;
        }

        _page = 1;
        _hasMore = true;
        for (var page = 1; page <= session.LoadedPages; page++)
        {
            var cached = _gameBanana.TryGetCachedSearch(gameId, query, page, PerPage, sort, categoryId);
            if (cached is null)
            {
                break;
            }

            foreach (var record in cached.Records.Where(r => r.ModelName == "Mod" && r.Id > 0))
            {
                Results.Add(new StoreModCardVm(record));
            }

            _page = page;

            // 用最后一页的元数据推有没有更多（口径与 LoadPageAsync 一致）
            var totalPages = cached.Metadata?.TotalPages ?? 0;
            var recordCount = cached.Metadata?.RecordCount ?? 0;
            if (totalPages > 0)
            {
                _hasMore = page < totalPages;
            }
            else if (recordCount > 0)
            {
                _hasMore = Results.Count < recordCount;
            }
            else
            {
                _hasMore = cached.Records.Count >= PerPage;
            }
        }

        if (Results.Count == 0)
        {
            return false;
        }

        HasMoreItems = _hasMore;
        StatusText = $"已显示上次缓存（{Results.Count} 个），正在后台更新…";
        return true;
    }

    // ==================== 二开：插件安装态 / GitHub 下载引导 ====================

    /// <summary>插件目录里有没有 GameBananaStore（plugin.json 在才算装好）。</summary>
    private void RefreshPluginState()
    {
        try
        {
            var directory = Path.Combine(
                App.GetService<OMniX.WinUI.Services.Plugins.PluginCatalogService>().PluginsDirectory(),
                "GameBananaStore");
            IsPluginInstalled = File.Exists(Path.Combine(directory, "plugin.json"));
        }
        catch (Exception e)
        {
            _logger.Warning(e, "GameBanana 插件状态检查失败");
        }
    }

    /// <summary>
    ///     引导页「下载安装」：从官方插件库拉 zip（与功能专区同一来源），
    ///     导入 GamesData\Plugins，装完直接进商店。
    /// </summary>
    [RelayCommand]
    private async Task DownloadPluginAsync()
    {
        if (IsDownloadingPlugin)
        {
            return;
        }

        PluginDownloadPercent = 1;
        var tempZip = Path.Combine(Path.GetTempPath(), $"omni-plugin-gamebanana-{Guid.NewGuid():N}.zip");

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OMniX");
            using var response = await client
                .GetAsync(PluginZipUrl, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(true);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? -1;
            await using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(true);
            await using var target = File.Create(tempZip);
            var buffer = new byte[81920];
            long read = 0;
            int n;
            while ((n = await source.ReadAsync(buffer).ConfigureAwait(true)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, n)).ConfigureAwait(true);
                read += n;
                if (total > 0)
                {
                    PluginDownloadPercent = Math.Max(1, (int)(100.0 * read / total));
                }
            }

            PluginDownloadPercent = 99;
            App.GetService<OMniX.WinUI.Services.Plugins.PluginCatalogService>()
                .ImportOfflinePackage(tempZip, GameContext.Current.Id);
        }
        catch (Exception e)
        {
            PluginDownloadPercent = 0;
            _logger.Warning(e, "GameBanana 插件下载失败");
            StatusText = $"插件下载失败：{e.Message}\n也可以手动下载 zip，解压到 GamesData\\Plugins\\GameBananaStore 后重进本页";
            return;
        }
        finally
        {
            try { File.Delete(tempZip); } catch { /* 无所谓 */ }
        }

        RefreshPluginState();
        PluginDownloadPercent = 0;
        StatusText = "插件已安装，正在打开 GameBanana…";
        _ = InitializeAsync();
    }

    /// <summary>引导页「打开 GitHub」：网络不行时自己去 Release 页手动下。</summary>
    [RelayCommand]
    private void OpenPluginGitHub()
    {
        try
        {
            App.GetService<OMniX.WinUI.Services.Plugins.PluginDependencyService>()
                .OpenUrl("https://github.com/aiertana/omnix-plugins/tree/main/GameBananaStore");
        }
        catch (Exception e)
        {
            _logger.Warning(e, "打开 GameBanana 插件仓库失败");
        }
    }

    /// <summary>
    ///     点卡片 → 打开既有的「从 GameBanana 下载 Mod」窗口（带所选角色），
    ///     下载和安装由那条现成链路完成。
    /// </summary>
    /// <summary>
    ///     二开：需要弹窗告知用户的失败（OpenMod 的静默 return 会变成「点了没反应」）。
    ///     页面 code-behind 订阅后弹 ContentDialog；VM 里拿不到 XamlRoot，只能由页面弹。
    /// </summary>
    public event Action<string>? RequestUserAlert;

    [RelayCommand]
    private void OpenMod(StoreModCardVm? card)
    {
        // 二开：以前 ProfileUrl 缺失 / 没选角色 / 开窗异常全都无声丢掉，
        // 用户感知就是「点了没反应」。现在每个分支都有可见反馈（弹窗）+ 状态栏。
        if (card is null || card.Id <= 0)
        {
            StatusText = "这张卡片缺少 Mod 编号，无法打开详情";
            RequestUserAlert?.Invoke("这张卡片缺少 Mod 编号，无法打开详情页。");
            return;
        }

        // 兜底：个别记录没带 _sProfileUrl 时按 id 拼标准详情页地址（apiv11 格式恒为 /mods/<id>）
        var url = card.ProfileUrl ?? $"https://gamebanana.com/mods/{card.Id}";

        if (SelectedCharacter is null)
        {
            StatusText = "先在底部选择要安装到的角色";
            RequestUserAlert?.Invoke("点击卡片前，先在底部选择要安装到的角色。\n点一下角色胶囊行里的头像即可选中。");
            return;
        }

        try
        {
            var uri = new Uri(url);
            var modPageWindow = new Views.GbModPageWindow(uri, SelectedCharacter.Moddable);
            _windowManager.CreateWindow(modPageWindow, identifier: $"GbModPage_{card.Id}");
            modPageWindow.BringToFront();
        }
        catch (Exception e)
        {
            _logger.Warning(e, "打开 GameBanana 下载页失败：{Url}", url);
            StatusText = $"打开下载页失败：{e.Message}";
            RequestUserAlert?.Invoke($"打开下载页失败：{e.Message}\n请检查网络/代理后重试。");
        }
    }
}

/// <summary>商店网格里的一张 Mod 卡。</summary>
public partial class StoreModCardVm : ObservableObject
{
    /// <summary>图片字节进程内缓存（缩略图/头像共用）。</summary>
    internal static readonly ConcurrentDictionary<string, byte[]> ImageCache = new();

    private static readonly GameBananaCoreService ImageDownloader = App.GetService<GameBananaCoreService>();

    public StoreModCardVm(ApiModSearchRecord record)
    {
        Id = record.Id;
        Name = record.Name;
        Author = record.Author?.AuthorName ?? "未知作者";
        ProfileUrl = record.ProfileUrl;
        Likes = record.LikeCount ?? 0;
        DateText = record.DateAdded is { } ts
            ? DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime().ToString("yyyy-MM-dd")
            : "";

        if (record.ThumbnailUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            _ = LoadImageInto(url, v => Thumbnail = v, 440);
        }
        else
        {
            Log.Debug("商店卡片 {Id} 没有可用的缩略图地址", record.Id);
        }

        // 作者头像（_aSubmitter._sAvatarUrl，没有就显示首字母占位）
        if (record.Author?.AvatarImageUrl is { } avatar && Uri.TryCreate(avatar, UriKind.Absolute, out _))
        {
            _ = LoadImageInto(avatar, v => AuthorAvatar = v, 48);
        }
    }

    [ObservableProperty] private ImageSource? _thumbnail;
    [ObservableProperty] private ImageSource? _authorAvatar;

    partial void OnAuthorAvatarChanged(ImageSource? value) =>
        OnPropertyChanged(nameof(ShowAvatarPlaceholder));

    public int Id { get; }
    public string Name { get; }
    public string Author { get; }
    public string? ProfileUrl { get; }
    public int Likes { get; }
    public string DateText { get; }

    /// <summary>作者名首字母（头像没加载出来时的占位）。</summary>
    public string AuthorInitial => string.IsNullOrEmpty(Author) ? "?" : Author[..1].ToUpperInvariant();

    /// <summary>头像未就绪时显示首字母占位。</summary>
    public bool ShowAvatarPlaceholder => AuthorAvatar is null;

    /// <summary>
    ///     图片统一从 CoreService 下载（带上代理与限流重试；本机 XAML
    ///     内建网络图下载不通），进程内缓存后解码。
    /// </summary>
    internal static async Task<byte[]> DownloadImageAsync(string url)
    {
        if (ImageCache.TryGetValue(url, out var cached))
        {
            return cached;
        }

        var bytes = await ImageDownloader.DownloadImageAsync(url).ConfigureAwait(true);
        ImageCache[url] = bytes;
        return bytes;
    }

    private static async Task LoadImageInto(string url, Action<ImageSource> setter, int decodeWidth)
    {
        try
        {
            var bytes = await DownloadImageAsync(url);
            var image = new BitmapImage { DecodePixelWidth = decodeWidth };
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            await image.SetSourceAsync(stream);
            setter(image);
        }
        catch (Exception e)
        {
            Log.Warning("商店图片下载失败 {Url}：{Message}", url, e.Message);
        }
    }
}

/// <summary>安装目标角色下拉项。</summary>
public sealed class CharacterOptionVm(string displayName, IModdableObject moddable)
{
    public string DisplayName { get; } = displayName;
    public IModdableObject Moddable { get; } = moddable;
}

/// <summary>GameBanana 分类 pill 项：null = 按游戏浏览全部。</summary>
public partial class CategoryOptionVm : ObservableObject
{
    public CategoryOptionVm(string displayName, GbCategoryItem? category, bool isSelected = false)
    {
        DisplayName = displayName;
        Id = category?.Id; // 分类编号：搜索 / 子分类加载全靠它（漏赋值会让一切分类筛选失效）
        CountText = category?.Count is { } n ? $"({n})" : "";
        _isSelected = isSelected;

        // 网络图标一律走 HttpClient 下载（这台机器 XAML 内建下载不通）
        if (category?.IconUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            _ = LoadIconAsync(url);
        }
    }

    [ObservableProperty] private ImageSource? _icon;
    [ObservableProperty] private bool _isSelected;

    partial void OnIconChanged(ImageSource? value) =>
        OnPropertyChanged(nameof(HasIcon));

    public bool HasIcon => Icon is not null;

    public string DisplayName { get; }
    public int? Id { get; }
    public string CountText { get; }

    private async Task LoadIconAsync(string url)
    {
        try
        {
            var bytes = await StoreModCardVm.DownloadImageAsync(url);
            var image = new BitmapImage { DecodePixelWidth = 40 };
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            await image.SetSourceAsync(stream);
            Icon = image;
        }
        catch (Exception e)
        {
            Log.Debug("商店分类图标下载失败 {Url}：{Message}", url, e.Message);
        }
    }
}
