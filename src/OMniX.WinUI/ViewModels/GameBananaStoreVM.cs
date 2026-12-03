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

    /// <summary>
    ///     WinUI 3 的 await 不保证回到 UI 线程（项目里其它服务也踩过这个坑）。
    ///     拿不到当前线程队列时退回主窗口队列 —— Results 等绑定集合必须在 UI
    ///     线程改，否则 GridView 收不到有效的 CollectionChanged，表现就是
    ///     「标题/胶囊切了、卡片还是上一个角色，切到别的页面再回来才对」。
    /// </summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcher =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() ?? App.MainWindow?.DispatcherQueue;

    /// <summary>把 UI 写入切回 DispatcherQueue 线程并等它执行完（结果应用用）。</summary>
    private Task RunOnUiAsync(Action action)
    {
        if (_uiDispatcher is null || _uiDispatcher.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_uiDispatcher.TryEnqueue(() =>
            {
                try
                {
                    action();
                    tcs.SetResult();
                }
                catch (Exception e)
                {
                    tcs.SetException(e);
                }
            }))
        {
            tcs.SetException(new InvalidOperationException("UI 线程队列不可用"));
        }

        return tcs.Task;
    }

    /// <summary>把 UI 写入投到 UI 线程、不等待（状态栏 / 加载环之类用）。</summary>
    private void RunOnUi(Action action)
    {
        if (_uiDispatcher is null || _uiDispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _uiDispatcher.TryEnqueue(() => action());
        }
    }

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

    // 二开：首页大 banner（本周最受欢迎前 3 的自动轮播主视觉）。
    public ObservableCollection<StoreModCardVm> BannerItems { get; } = new();

    /// <summary>banner 当前页（FlipView 双向绑定，自动轮换与手动切共用）。</summary>
    [ObservableProperty] private int _bannerIndex;

    /// <summary>banner 轮换计时器（数据就绪后启动，5 秒一换）。</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _bannerTimer;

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

    /// <summary>
    ///     结果列表。刻意做成可通知属性：每次加载完整体替换实例，触发
    ///     PropertyChanged("Results") 让 x:Bind 重新赋值 GridView.ItemsSource。
    ///     这等价于「切到别的页面再回来」的控件重建，但直接发生在点击链路里，
    ///     不依赖 CollectionChanged 是否被虚拟化容器正确接收。
    /// </summary>
    [ObservableProperty] private ObservableCollection<StoreModCardVm> _results = new();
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

    /// <summary>
    ///     当前浏览条件的唯一键（游戏 / 关键词 / 排序 / 分类 / 周榜模式）。
    ///     请求回来时复核一次：哪怕 generation 侥幸对上，只要浏览条件已经变了，
    ///     整批结果也丢弃 —— 防止「上一个角色 / 全部 Mod」的卡片混进新列表。
    /// </summary>
    private string _activeViewKey = string.Empty;

    /// <summary>
    ///     当前浏览条件（显式固化，对齐独立插件版「直接按 cat_id 查」的做法）。
    ///     以前 BuildRequest 直接读 SelectedSubCategory / SelectedRootCategory /
    ///     SearchText 这些 XAML 选中态：分类加载、会话恢复、自动定位安装角色等
    ///     异步流程随时会改写它们，结果就是「点了 Verina 却按 Skins 全量（2932 条）
    ///     发请求」。现在只有用户主动切分类/排序/搜索才会改这三个字段。
    /// </summary>
    private string? _activeQuery;
    private string? _activeSort;
    private int? _activeCategoryId;
    private bool _browseInitialized;

    private static string MakeViewKey(int gameId, string? query, string? sort, int? categoryId, string? sectionViewMode) =>
        $"{gameId}|{query ?? ""}|{sort ?? ""}|{categoryId?.ToString() ?? ""}|{sectionViewMode ?? ""}";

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
        _activeQuery = null;
        _activeCategoryId = root.Id; // 根分类整体；null = 全部 Mod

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

        // 无子分类的一级（Other/Misc、UI）也要刷新列表（直接调，理由同上）
        Reload(forceRefresh: true);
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
        _activeQuery = null;
        _activeCategoryId = sub.Id; // 「全部」= 根分类 id，角色 = GB 子分类 id
        Reload(forceRefresh: true);
    }

    /// <summary>顶部角色面板对应的根分类 Id（各游戏叫法不同，见 CharacterRootNames）。</summary>
    private int? _pickerRootCategoryId;

    /// <summary>角色列表实际来源的分类 Id：多数游戏 == 根分类，原神是 Skins 下的 Characters。</summary>
    private int? _characterLeafCategoryId;

    /// <summary>
    ///     各游戏「角色所在的分类」叫法不同：鸣潮 Skins、原神 Skins/Characters、
    ///     绝区零 Character Skins / Bangboo Skins。按优先级尝试，别再只认 "Skins"。
    /// </summary>
    private static readonly string[] CharacterRootNames =
    {
        "Skins", "Character Skins", "Characters", "Character", "Character Models",
        "Bangboo Skins", "Character & Skins", "Skins & Characters"
    };

    private static bool IsCharacterGroupName(string name) =>
        name.Equals("Characters", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Character Skins", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Character", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Character Models", StringComparison.OrdinalIgnoreCase);

    /// <summary>按名字优先级列出可能的角色根分类（精确 → 模糊兜底，去重）。</summary>
    private IEnumerable<CategoryOptionVm> CharacterRootCandidates()
    {
        var seen = new HashSet<CategoryOptionVm>();
        foreach (var name in CharacterRootNames)
        {
            var exact = RootCategories.FirstOrDefault(
                c => c.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (exact is not null && seen.Add(exact))
            {
                yield return exact;
            }
        }

        foreach (var c in RootCategories.Where(c =>
                     (c.DisplayName.Contains("character", StringComparison.OrdinalIgnoreCase) ||
                      c.DisplayName.Contains("skin", StringComparison.OrdinalIgnoreCase)) &&
                     !c.DisplayName.Contains("misc", StringComparison.OrdinalIgnoreCase)))
        {
            if (seen.Add(c))
            {
                yield return c;
            }
        }
    }

    /// <summary>名字规范化：去空格/连字符/下划线 + 小写，用于角色中英名匹配。</summary>
    private static string NormalizeName(string name) =>
        name.Replace(" ", "").Replace("-", "").Replace("_", "").ToLowerInvariant();

    /// <summary>
    ///     打开顶部角色面板前确保数据已就绪。
    ///     以前只认根分类名 "Skins"：原神叫 Skins 但下面还有一层
    ///     Weapons / Characters / Entities-NPCs，真正的 127 个角色在 Characters
    ///     里，于是 pill 行显示成大类（"上一级的"），切到别的游戏也一样。
    ///     现在按名字优先级找角色根，必要时再往下钻一层到真正的角色级。
    /// </summary>
    [RelayCommand]
    private async Task EnsureCharacterPickerAsync()
    {
        if (_allSubCategories.Count > 0)
        {
            return;
        }

        foreach (var candidate in CharacterRootCandidates().ToList())
        {
            if (candidate.Id is not { } rootId)
            {
                continue;
            }

            IReadOnlyList<GbCategoryItem> subs;
            try
            {
                subs = await _gameBanana.GetSubCategoriesAsync(rootId).ConfigureAwait(true);
            }
            catch (Exception e)
            {
                _logger.Debug(e, "角色根分类 {Name} 子分类加载失败", candidate.DisplayName);
                continue;
            }

            if (subs.Count == 0)
            {
                continue;
            }

            var leafId = rootId;
            var extraCategories = new List<GbCategoryItem>();

            // 有些游戏（原神）角色根下还是大类：Skins → Weapons / Characters /
            // Entities-NPCs → 各角色。若存在 Characters 且它下面更细，就钻一层，
            // 同时把兄弟大类（Weapons / Entities-NPCs）保留成可点的 pill。
            var characterGroup = subs.FirstOrDefault(s => IsCharacterGroupName(s.Name));
            if (characterGroup is not null && characterGroup.Id > 0)
            {
                try
                {
                    var deeper = await _gameBanana.GetSubCategoriesAsync(characterGroup.Id)
                        .ConfigureAwait(true);
                    if (deeper.Count > subs.Count)
                    {
                        extraCategories.AddRange(subs.Where(s => s.Id != characterGroup.Id));
                        leafId = characterGroup.Id;
                        subs = deeper;
                    }
                }
                catch (Exception e)
                {
                    _logger.Debug(e, "角色分组 {Name} 子分类加载失败", characterGroup.Name);
                }
            }

            _pickerRootCategoryId = rootId;
            _characterLeafCategoryId = leafId;
            _logger.Information("GB角色分类 根={Root}({RootId}) 叶={LeafId} 条目={Count}",
                candidate.DisplayName, rootId, leafId, subs.Count);

            RunOnUi(() =>
            {
                _allSubCategories.Clear();
                SubCategories.Clear();
                // 首项「全部」= 角色列表所属分类整体（原神是 Characters，鸣潮是 Skins）
                _allSubCategories.Add(new CategoryOptionVm("全部",
                    new GbCategoryItem(leafId, candidate.DisplayName)));
                foreach (var sub in subs)
                {
                    _allSubCategories.Add(new CategoryOptionVm(sub.Name, sub));
                }

                foreach (var extra in extraCategories)
                {
                    _allSubCategories.Add(new CategoryOptionVm(extra.Name, extra));
                }

                RebuildFilteredSubCategories();
                RebuildPillItems();
            });
            return;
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

    partial void OnHasMoreItemsChanged(bool value)
    {
        OnPropertyChanged(nameof(LoadMoreVisibility));
        OnPropertyChanged(nameof(CanLoadMore));
    }

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(CanLoadMore));

    partial void OnHasSubCategoriesChanged(bool value) =>
        OnPropertyChanged(nameof(SubCategoriesVisibility));

    /// <summary>当前生效的排序下标（结果态排序 tabs 高亮）。</summary>
    [ObservableProperty] private int _activeSortIndex;

    /// <summary>当前浏览的分区标识：week / 1 / 2 / 3，空串 = 角色分类或搜索。</summary>
    [ObservableProperty] private string _activeSectionKey = string.Empty;

    /// <summary>Timbre 式错误态：加载失败给可见提示和重试入口，而不是只改一行状态栏。</summary>
    [ObservableProperty] private bool _hasError;

    [ObservableProperty] private string _errorMessage = string.Empty;

    public Microsoft.UI.Xaml.Visibility ErrorVisibility =>
        HasError ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnHasErrorChanged(bool value) => OnPropertyChanged(nameof(ErrorVisibility));

    /// <summary>加载中禁用「加载更多」，避免点击被防抖静默忽略（Timbre 的 busy 态）。</summary>
    public bool CanLoadMore => HasMoreItems && !IsLoading;

    /// <summary>结果态排序 tabs 的高亮态。</summary>
    public bool SortTab0Active => ActiveSortIndex == 0;
    public bool SortTab1Active => ActiveSortIndex == 1;
    public bool SortTab2Active => ActiveSortIndex == 2;
    public bool SortTab3Active => ActiveSortIndex == 3;

    partial void OnActiveSortIndexChanged(int value)
    {
        foreach (var name in new[] { nameof(SortTab0Active), nameof(SortTab1Active), nameof(SortTab2Active), nameof(SortTab3Active) })
        {
            OnPropertyChanged(name);
        }
    }

    [ObservableProperty] private CharacterOptionVm? _selectedCharacter;
    [ObservableProperty] private string _gameName = GameContext.Current.FallbackName;

    public GameBananaStoreVM()
    {
        LoadCharacters();
        WeeklyPopular.CollectionChanged += (_, _) => OnPropertyChanged(nameof(WeeklyVisibility));
        BannerItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(BannerVisibility));
            StartBannerTimer();
        };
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

        if (SelectedStoreGame is not null && _loadedStoreKey == SelectedStoreGame.Key && _browseInitialized)
        {
            // 页面重入（VM 单例、Page transient）：保持当前分类和列表不动。
            // 判断条件不能是 Results.Count > 0 —— Reload 会先清屏，此时重入会从
            // 头跑 LoadStoreGameAsync（会话恢复 / 自动定位安装角色），把用户刚
            // 选的角色覆盖掉，列表就变成 Skins 全量那一批。只看是否已初始化过。
            _ = LoadStoreSectionsAsync(_loadGeneration);
            return;
        }

        var sessionKey = LoadSessionSnapshot()?.StoreGameKey;
        // 二开：默认跟随主程序当前管理的游戏。GameContext 启动时定一次、
        // 会话内不变（切游戏要重启），所以每次进商店都对齐它；
        // 以前会话快照优先，重启换游戏后商店还停在上次的游戏上。
        // 当前游戏不受商店支持时才回退会话快照 / 第一个支持的游戏。
        var targetKey = GameIds.ContainsKey(GameContext.Current.Id)
            ? GameContext.Current.Id
            : sessionKey is not null && GameIds.ContainsKey(sessionKey)
                ? sessionKey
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
        // null 只出现在初始反序列化路径；已加载同一游戏时不重复加载。
        // 判断不能用 Results.Count：Reload 会先清屏，那一刻若 XAML 回写
        // SelectedStoreGame 就会再跑一遍 LoadStoreGameAsync，重新恢复会话 /
        // 自动定位安装角色，把用户刚点的分类冲掉（分类功能「完全失效」）。
        if (value is null || (value.Key == _loadedStoreKey && _browseInitialized))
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
            // 加载流程一旦启动就标记已初始化：后面页面重入 / XAML 回写都不再
            // 重跑初始化，避免打断在途的分类请求。
            _browseInitialized = true;
            GameName = storeGame.DisplayName;
            LoadCharacters();

            await LoadCategoriesAsync().ConfigureAwait(true);
        await EnsureCharacterPickerAsync().ConfigureAwait(true);
        RebuildPillItems();

        var session = LoadSessionSnapshot();
        if (session is not null && session.StoreGameKey == storeGame.Key && RestoreFromSession(session))
        {
            // 只恢复了浏览条件，列表一律联网重拉 —— 不再秒显可能已经串了角色的缓存
            Reload(forceRefresh: true);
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

        // 默认浏览：走统一加载管线（先清屏 → generation++ → 后台请求），
        // 不再 await 一个 AsyncRelayCommand 的私有方法，避免并发被吞。
        Reload();
        _ = LoadStoreSectionsAsync(_loadGeneration);
        }
        catch (Exception e)
        {
            _logger.Error(e, "GB商店 加载 {K} 失败", storeGame.Key);
            StatusText = "商店加载失败：" + e.Message;
            _browseInitialized = false; // 允许下次重入时重试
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

        /// <summary>
        ///     二开：顶部大 banner —— 用「本周最受欢迎」的前 3 条（与周榜同一数据源、
        ///     同一份 30 分钟快照），并起 5 秒自动轮换计时器；FlipView 仍可手动左右切。
        /// </summary>
        private async Task LoadBannerAsync(int generation)
        {
            if (SelectedStoreGame is null)
            {
                return;
            }

            try
            {
                var records = await _gameBanana
                    .GetWeeklyPopularAsync(SelectedStoreGame.BananaGameId)
                    .ConfigureAwait(true);

                if (generation != _loadGeneration)
                {
                    return;
                }

                BannerItems.Clear();
                foreach (var record in records.Take(3))
                {
                    BannerItems.Add(new StoreModCardVm(record));
                }
            }
            catch (Exception e)
            {
                _logger.Debug(e, "GameBanana banner 加载失败");
            }
        }

        /// <summary>banner 自动轮换：数据就绪后起 5 秒计时器，循环切 BannerIndex。</summary>
        private void StartBannerTimer()
        {
            if (_bannerTimer is not null)
            {
                return;
            }

            _bannerTimer = App.MainWindow.DispatcherQueue.CreateTimer();
            _bannerTimer.Interval = TimeSpan.FromSeconds(5);
            _bannerTimer.Tick += (_, _) =>
            {
                if (BannerItems.Count == 0)
                {
                    return;
                }

                BannerIndex = (BannerIndex + 1) % BannerItems.Count;
            };
            _bannerTimer.Start();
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

            RunOnUi(setBusy);
            try
            {
                var result = await _gameBanana
                    .SearchModsAsync(SelectedStoreGame.BananaGameId, null, 1, 12, sort, null)
                    .ConfigureAwait(true);

                await RunOnUiAsync(() =>
                {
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
                }).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.Debug(e, "GameBanana {Label} 分区加载失败", label);
            }
            finally
            {
                RunOnUi(() => clearBusy(false));
            }
        }

        /// <summary>
        ///     分区「查看全部」统一入口（Timbre 式 route 切换）：每次都把浏览条件整体换成
        ///     新状态、清空旧列表、递增 generation 再重新加载 —— 从周榜返回后点
        ///     「本周新增」必然重新请求，不会停在上一份数据上。
        ///
        ///     刻意用同步 RelayCommand（不是 async Task 的 AsyncRelayCommand）：
        ///     后者默认禁止并发执行，上一次加载还在途时 Execute 会被 CanExecute
        ///     静默忽略（按钮还会被禁用），表现就是「点了没反应 / 好像是缓存」。
        ///     这里同步把状态换好、内部 fire-and-forget 加载，命令立即返回，
        ///     并发安全由 generation 代号保证（最新一次胜出）。
        /// </summary>
        [RelayCommand]
        private void ViewAllSection(string key)
        {
            SearchText = string.Empty;
            SelectedRootCategory = null;
            SelectedSubCategory = null;
            // 不再清空 SelectedCharacter：详情页自带安装目标选择器，
            // 「查看 Mod」和「装到哪个角色」是两件事（Timbre 的 look / add 分离）。
            SelectedSortIndex = 0;

            switch (key)
            {
                case "week":
                    _sectionTitleOverride = "本周最受欢迎";
                    _sectionViewMode = "week";
                    break;
                case "1":
                    _sectionTitleOverride = "本周新增";
                    _sectionViewMode = null;
                    SelectedSortIndex = 1;
                    break;
                case "2":
                    _sectionTitleOverride = "下载最多";
                    _sectionViewMode = null;
                    SelectedSortIndex = 2;
                    break;
                case "3":
                    _sectionTitleOverride = "本月最受欢迎";
                    _sectionViewMode = null;
                    SelectedSortIndex = 3;
                    break;
                default:
                    return;
            }

            ActiveSectionKey = key;
            ActiveSortIndex = SelectedSortIndex;
            _activeQuery = null;
            _activeCategoryId = null; // 榜单/分区是跨角色的，不带分类过滤
            _activeSort = key == "week" || SelectedSortIndex == 0
                ? null
                : Sorts[SelectedSortIndex];
            SetBrowsingHome(false);
            OnPropertyChanged(nameof(FilterTitleText));
            Reload(forceRefresh: true);
        }

        /// <summary>结果态排序 tabs：保留当前标题，只换排序并重新加载。</summary>
        public void ChangeSort(int index)
        {
            if (index < 0 || index >= Sorts.Length)
            {
                return;
            }

            _sectionViewMode = null;
            ActiveSectionKey = string.Empty;
            SelectedSortIndex = index;
            ActiveSortIndex = index;
            // 只换排序；关键词和角色分类都保留
            _activeSort = index > 0 ? Sorts[index] : null;
            // 标题跟着排序变，别还挂着上一个分区的名字
            _sectionTitleOverride = index switch
            {
                0 => "最新发布",
                1 => "最近更新",
                2 => "下载最多",
                3 => "最多点赞",
                _ => null
            };
            OnPropertyChanged(nameof(FilterTitleText));
            SetBrowsingHome(false);
            Reload(forceRefresh: true);
        }

        /// <summary>
        ///     重新加载当前浏览状态：先清屏再发请求（Timbre 切路由时先清空 results），
        ///     用户能明确看到「正在换一批」，不会新旧数据混在一起或停在旧列表。
        /// </summary>
        private void Reload(bool forceRefresh = false)
        {
            // 从 UI 线程启动加载：ConfigureAwait(true) 才有机会捕获 UI 上下文，
            // 清屏也必须在 UI 线程，否则当前 GridView 不会重画。
            RunOnUi(() =>
            {
                _page = 1;
                _hasMore = true;
                // 点角色/分区的瞬间就换掉整个集合实例 → 立刻重绑、旧卡片马上消失
                Results = new();
                HasMoreItems = false;
                HasError = false;

                var (gameId, query, sort, categoryId) = BuildRequest();
                _activeViewKey = MakeViewKey(gameId, query, sort, categoryId, _sectionViewMode);
                StatusText = "加载中…";

                var generation = ++_loadGeneration;
                // replace=true：请求回来时再清一次屏，保证这批结果就是整个列表，
                // 中间任何后台刷新塞进来的旧分类卡片都会被冲掉。
                _ = LoadPageAsync(generation, forceRefresh, _activeViewKey, replace: true);
            });
        }

        /// <summary>工具栏「刷新」/ 错误态「重试」：强制绕过周榜缓存再拉一次。</summary>
        [RelayCommand]
        private void Refresh() => Reload(forceRefresh: true);

    /// <summary>切换商店游戏 / 重新初始化时清干净所有浏览状态。</summary>
    private void ResetBrowse()
    {
        // 绑定的集合 / 属性都必须在 UI 线程改（切游戏时也会走到这里）
        RunOnUi(() =>
        {
            _page = 1;
            _hasMore = true;
            _lastQuery = null;
            _lastSort = null;
            _loadGeneration++;
            _pickerRootCategoryId = null;
            _characterLeafCategoryId = null;
            Results = new();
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
            ActiveSortIndex = 0;
            ActiveSectionKey = string.Empty;
            _activeViewKey = string.Empty;
            _activeQuery = null;
            _activeSort = null;
            _activeCategoryId = null;
            _browseInitialized = false;
            HasError = false;
            _sectionTitleOverride = null;
            _sectionViewMode = null;
            SelectedRootCategory = null;
            SelectedSubCategory = null;
            SelectedCharacter = null;
            HasSubCategories = false;
            SubCategoryFilter = string.Empty;
            StatusText = string.Empty;
            // 切游戏后回到首页分区态，别把上一次的结果态留着
            SetBrowsingHome(true);
        });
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
        // 二开：_allSubCategories[0] 是面板用的「全部」（Skins/Characters 整体），
        // pill 行不再重复放第二个「全部」—— 全量浏览由「全部 Mod」承担。
        foreach (var sub in _allSubCategories.Skip(1))
        {
            PillItems.Add(sub);
        }

        foreach (var root in RootCategories.Where(r =>
                     r.Id is not null && r.Id != _pickerRootCategoryId))
        {
            PillItems.Add(root);
        }
    }

    /// <summary>
    ///     按 GB 分类名（英文）找回本地角色：先比对显示名，再走 identifier（含 Keys 别名）。
    /// </summary>
    private CharacterOptionVm? MatchCharacter(string gbName)
    {
        var byName = Characters.FirstOrDefault(
            c => c.DisplayName.Equals(gbName, StringComparison.OrdinalIgnoreCase));
        if (byName is not null)
        {
            return byName;
        }

        try
        {
            if (_gameService.GetCharacterByIdentifier(gbName, includeDisabledCharacters: true) is { } character)
            {
                return Characters.FirstOrDefault(c => ReferenceEquals(c.Moddable, character));
            }
        }
        catch (Exception e)
        {
            _logger.Debug(e, "按分类名找回本地角色失败：{Name}", gbName);
        }

        return null;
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

        // 关键：把这次点击的分类 id 直接固化下来（独立插件版就是直接按 cat_id 查）。
        // 后面分类重载 / 会话恢复 / 自动定位安装角色把 SelectedSubCategory 改掉，
        // 也不会影响正在进行的这次请求。
        // null = 全部 Mod（全游戏）；角色 = GB 子分类 id；「全部」= Skins 根分类 id。
        _activeQuery = null;
        _activeSort = null;
        _activeCategoryId = item.Id;

        // 分区「查看全部」留下的排序下标 / 周榜模式必须一并清掉：否则点角色后
        // 仍按上一分区的排序或周榜数据加载，看起来就是「头像点了没反应、
        // 还是本周最受欢迎那批 mod」。
        SelectedSortIndex = 0;
        _sectionTitleOverride = null;
        _sectionViewMode = null;
        ActiveSectionKey = string.Empty;
        ActiveSortIndex = 0;
        OnPropertyChanged(nameof(FilterTitleText));

        // 同时把角色胶囊同步到 SelectedCharacter（GB 分类名是英文、本地显示名
        // 是中文，走 identifier 匹配）；匹配不上就保留原值 / 兜底第一个角色，
        // 保证详情页始终有默认安装目标、点卡片不会再被拦截。
        if (subSelection is not null)
        {
            SelectedCharacter = MatchCharacter(subSelection.DisplayName) ?? SelectedCharacter;
        }

        SelectedCharacter ??= Characters.FirstOrDefault();
        SetBrowsingHome(item.Id is null);

        // 不走 SearchCommand：AsyncRelayCommand 默认禁止并发，上一次加载在途时
        // Execute 会被静默忽略。统一走 Reload（清空 → generation++ → 重新请求）。
        Reload(forceRefresh: true);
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

        // 只读显式固化的浏览条件，不再读 XAML 选中态 —— 那些字段会被分类加载、
        // 会话恢复、自动定位安装角色等后台流程改写，正是「点 Verina 却查出
        // Skins 全量 2932 条」的根因。
        return (SelectedStoreGame.BananaGameId, _activeQuery, _activeSort, _activeCategoryId);
    }

    [RelayCommand]
    private void Search()
    {
        // 搜索也是一次全新的浏览状态：清掉分区标题 / 周榜模式，切结果态再加载。
        _sectionTitleOverride = null;
        _sectionViewMode = null;
        ActiveSectionKey = string.Empty;
        ActiveSortIndex = SelectedSortIndex;
        _activeQuery = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        _activeSort = SelectedSortIndex > 0 && SelectedSortIndex < Sorts.Length
            ? Sorts[SelectedSortIndex]
            : null;
        _activeCategoryId = null; // 搜索是全局的，忽略当前角色分类
        SetBrowsingHome(false);
        OnPropertyChanged(nameof(FilterTitleText));
        Reload(forceRefresh: true);
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!_hasMore || IsLoading)
        {
            return;
        }

        _page++;
        await LoadPageAsync(_loadGeneration, viewKey: _activeViewKey, replace: false).ConfigureAwait(true);
    }

    private async Task LoadPageAsync(int generation, bool forceRefresh = false,
        string? viewKey = null, bool replace = false)
    {
        var (gameId, query, sort, categoryId) = BuildRequest();
        if (gameId == 0)
        {
            StatusText = $"暂未支持 {GameName} 的在线商店（缺 GameBanana 游戏 Id）";
            return;
        }

        viewKey ??= MakeViewKey(gameId, query, sort, categoryId, _sectionViewMode);
        IsLoading = true;
        HasError = false;
        StatusText = "加载中…";
        // 诊断日志：分类筛选是否正常，看这一行 cat= 即可（角色应为 GB 子分类 id）
        _logger.Information(
            "GB浏览 请求 game={Game} q={Query} sort={Sort} cat={Cat} page={Page} gen={Gen} key={Key}",
            gameId, query, sort, categoryId, _page, generation, viewKey);

        // 二开：周榜模式 —— 「本周最受欢迎 → 查看全部」，数据来自 hero_week
        // 动态（没有排序端点）。查看全部要拉完整榜单（60 条 / 最多 6 页动态），
        // 并支持强制刷新绕过 30 分钟缓存，避免「点了还是那几条」。
        if (_sectionViewMode == "week")
        {
            try
            {
                var weekly = await _gameBanana
                    .GetWeeklyPopularAsync(gameId, 60, 6, forceRefresh: forceRefresh)
                    .ConfigureAwait(true);
                // 绑定集合 / 可观察属性的写入必须在 UI 线程，否则 GridView 不刷新
                await RunOnUiAsync(() =>
                {
                    if (generation != _loadGeneration || viewKey != _activeViewKey)
                    {
                        return;
                    }

                    var next = new ObservableCollection<StoreModCardVm>(
                        weekly.Where(r => r.ModelName == "Mod" && r.Id > 0)
                            .Select(r => new StoreModCardVm(r)));
                    Results = next; // 整体替换 → 立即重绑，无需切页面

                    _hasMore = false;
                    HasMoreItems = false;
                    StatusText = next.Count == 0 ? "本周没有热门 Mod" : $"共 {next.Count} 个本周热门";
                }).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.Warning(e, "加载完整周榜失败");
                RunOnUi(() =>
                {
                    if (generation != _loadGeneration || viewKey != _activeViewKey)
                    {
                        return;
                    }

                    _hasMore = false;
                    SetLoadError("周榜加载失败，稍后再试");
                });
            }
            finally
            {
                // 只有当前这一代请求能收尾：旧请求不能把新请求的加载态提前关掉
                RunOnUi(() =>
                {
                    if (generation == _loadGeneration)
                    {
                        IsLoading = false;
                    }
                });
            }

            return;
        }

        _lastQuery = query;
        _lastSort = sort;

        try
        {
            var result = await _gameBanana
                .SearchModsAsync(gameId, query, _page, PerPage, sort, categoryId,
                    bypassCache: forceRefresh)
                .ConfigureAwait(true);

            // 结果应用整块切到 UI 线程：Results 是 GridView 的 ItemsSource，
            // 在线程池线程 Clear/Add 不会让当前页面重画（日志里数据是对的，
            // 界面却停在上一批卡片，切页面重建控件才显示正确内容）。
            await RunOnUiAsync(() =>
            {
                // 搜索条件又变了 → 这页过期，整批丢弃（Timbre 的 token 竞态保护）
                if (generation != _loadGeneration || viewKey != _activeViewKey)
                {
                    _logger.Information(
                        "GB浏览 丢弃过期结果 gen={Gen} key={Key} 当前gen={Cur} 当前key={CurKey}",
                        generation, viewKey, _loadGeneration, _activeViewKey);
                    return;
                }

                if (result is null)
                {
                    SetLoadError("GameBanana 没有返回数据");
                    _hasMore = false;
                    return;
                }

                // 第一页（切分类 / 排序 / 搜索 / 刷新）：整体替换集合实例，
                // 触发 PropertyChanged("Results") 让 GridView 立即重绑 —— 等同
                // 「切页面回来」的效果，但直接发生在点击链路里。
                // 只有「加载更多」才在当前集合上追加。
                var cards = result.Records
                    .Where(r => r.ModelName == "Mod" && r.Id > 0)
                    .Select(r => new StoreModCardVm(r))
                    .ToList();

                if (replace)
                {
                    Results = new ObservableCollection<StoreModCardVm>(cards);
                }
                else
                {
                    foreach (var card in cards)
                    {
                        Results.Add(card);
                    }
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

                _logger.Information("GB浏览 写入 cat={Cat} gen={Gen} 共 {Count} 首条={First} 线程UI={OnUi}",
                    categoryId, generation, Results.Count,
                    result.Records.FirstOrDefault(r => r.ModelName == "Mod")?.Name ?? "-",
                    _uiDispatcher?.HasThreadAccess ?? true);

                SaveSessionSnapshot(query, sort, categoryId);
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "GameBanana 搜索失败");
            RunOnUi(() =>
            {
                if (generation != _loadGeneration || viewKey != _activeViewKey)
                {
                    return;
                }

                // 区分网络不通和其它错误，给用户能落地的指引而不是干转
                StatusText = e switch
                {
                    TaskCanceledException or TimeoutRejectedException =>
                        "GameBanana 连接超时——加速器没开或节点失效？右上角代理设置里可测试连接",
                    HttpRequestException =>
                        "GameBanana 连接失败——检查加速器/代理设置（右上角代理图标 → 测试连接）",
                    _ => $"加载失败：{e.Message}"
                };
                ErrorMessage = "加载失败，点「重试」再试一次；仍不行就检查右上角代理设置";
                HasError = true;
                _hasMore = false;
            });
        }
        finally
        {
            RunOnUi(() =>
            {
                if (generation == _loadGeneration)
                {
                    IsLoading = false;
                }
            });
        }
    }

    /// <summary>Timbre 式错误态：状态栏简讯 + 可见的重试提示。</summary>
    private void SetLoadError(string status)
    {
        StatusText = status;
        ErrorMessage = status + "，点「重试」重新加载";
        HasError = true;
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

        var viewKey = MakeViewKey(gameId, query, sort, categoryId, _sectionViewMode);
        try
        {
            var fresh = await _gameBanana
                .SearchModsAsync(gameId, query, 1, PerPage, sort, categoryId, bypassCache: true)
                .ConfigureAwait(true);

            await RunOnUiAsync(() =>
            {
                // 浏览条件在请求期间变过（用户切了角色 / 排序）→ 整批丢弃
                if (generation != _loadGeneration || viewKey != _activeViewKey || fresh is null)
                {
                    return;
                }

                // 整批替换（连集合实例一起换），保证 GridView 立即重绑
                var next = new ObservableCollection<StoreModCardVm>(
                    fresh.Records.Where(r => r.ModelName == "Mod" && r.Id > 0)
                        .Select(r => new StoreModCardVm(r)));
                Results = next;

                StatusText = $"已更新到最新（共 {next.Count} 个）";
                SaveSessionSnapshot(query, sort, categoryId);
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "GameBanana 后台刷新失败（保留缓存显示）");
            RunOnUi(() => StatusText = "网络不稳，正在显示上次缓存；点「搜索」可重试");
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
        ActiveSortIndex = session.SortIndex;
        ActiveSectionKey = string.Empty;
        _sectionViewMode = null;
        _sectionTitleOverride = session.SortIndex switch
        {
            1 => "本周新增",
            2 => "下载最多",
            3 => "本月最受欢迎",
            _ => null
        };
        // 上次停在结果态（有排序 / 分类 / 关键词）就直接回结果态，
        // 否则秒显出来的缓存列表会藏在首页分区后面看不见。
        var backToResults = session.SortIndex > 0 || session.RootCategoryId is not null
            || session.SubCategoryId is not null || !string.IsNullOrEmpty(session.Query);
        SetBrowsingHome(!backToResults);
        OnPropertyChanged(nameof(FilterTitleText));

        // 会话恢复必须同步补齐显式浏览条件，否则 BuildRequest 会按默认的
        // 全游戏条件去读缓存，秒显出来的就是「全部 Mod」那一批旧数据。
        _activeQuery = string.IsNullOrWhiteSpace(session.Query) ? null : session.Query;
        _activeSort = session.SortIndex > 0 && session.SortIndex < Sorts.Length
            ? Sorts[session.SortIndex]
            : null;
        _activeCategoryId = session.SubCategoryId ?? session.RootCategoryId;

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

        // 二开修复：不再把磁盘缓存逐页塞进 Results 做「秒显」。
        // 会话快照里的分类 id 可能是旧版本写错的（用户就遇到过「打开后卡片
        // 全是其它角色」），缓存页数和当前分类对不上时还会残留旧卡片。
        // 现在只恢复浏览条件和视图状态，列表一律走 Reload 重新联网拉取；
        // 网络失败时 Core 层仍按当前分类回退自己的快照，不会白屏。
        RunOnUi(() =>
        {
            Results = new();
            HasMoreItems = false;
            StatusText = "正在加载上次的浏览结果…";
        });
        _activeViewKey = MakeViewKey(gameId, query, sort, categoryId, _sectionViewMode);
        _page = 1;
        _hasMore = true;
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

    /// <summary>
    ///     二开：请求打开 Mod 详情页（页面内嵌 overlay，不再弹独立窗口 —— 参考 Timbre
    ///     的页面内导航）。页面订阅后创建 GbModDetailView 覆盖商店列表。
    /// </summary>
    public event Action<Uri, IModdableObject?>? DetailRequested;

    /// <summary>
    ///     二开：首页分区态 / 筛选结果态。选「全部 Mod」时显示 banner+分区，选角色
    ///     或其它分类时显示搜索网格 —— 之前分区容器没有可见性绑定，点角色后分区
    ///     依然杵在结果上方，看起来像「没切换到该角色的 mod 界面」。
    /// </summary>
    public bool IsBrowsingHome { get; private set; } = true;

    public Microsoft.UI.Xaml.Visibility HomeVisibility =>
        IsBrowsingHome ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility ResultsVisibility =>
        IsBrowsingHome ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>二开：分区「查看全部」时的筛选条标题覆盖（周榜/排序名，点 pill 时清空）。</summary>
    private string? _sectionTitleOverride;

    /// <summary>
    ///     二开：主列表视图模式。null = 普通搜索；"week" = 周榜（数据来自
    ///     hero_week 动态，没有排序端点）。挂在 LoadPageAsync 统一管线上，
    ///     由 generation 代号管并发。
    /// </summary>
    private string? _sectionViewMode;

    /// <summary>筛选条文本（结果态顶部显示当前在浏览谁）。</summary>
    public string FilterTitleText
    {
        get
        {
            if (_sectionTitleOverride is not null)
            {
                return _sectionTitleOverride;
            }

            if (SelectedSubCategory is not null)
            {
                return SelectedSubCategory.DisplayName;
            }

            return SelectedRootCategory?.DisplayName ?? string.Empty;
        }
    }

    private void SetBrowsingHome(bool value)
    {
        if (IsBrowsingHome == value)
        {
            return;
        }

        IsBrowsingHome = value;
        OnPropertyChanged(nameof(IsBrowsingHome));
        OnPropertyChanged(nameof(HomeVisibility));
        OnPropertyChanged(nameof(ResultsVisibility));
        OnPropertyChanged(nameof(FilterTitleText));
    }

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

        try
        {
            // 二开：删掉「点卡片前先选角色」的遗留拦截 —— 查看与安装是两件事
            // （Timbre 的 look / add 分离）。详情页自带安装目标选择器，这里只把
            // 上次选的角色当默认值带过去；没有默认角色就传 null，详情页会
            // 自动选中角色表第一项，用户随时可改。现在点任何卡片都能进详情。
            var uri = new Uri(url);
            DetailRequested?.Invoke(uri, SelectedCharacter?.Moddable ?? Characters.FirstOrDefault()?.Moddable);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "打开 GameBanana 详情页失败：{Url}", url);
            StatusText = $"打开详情页失败：{e.Message}";
            RequestUserAlert?.Invoke($"打开详情页失败：{e.Message}\n请检查网络/代理后重试。");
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
