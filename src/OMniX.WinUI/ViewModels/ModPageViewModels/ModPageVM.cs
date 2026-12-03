using System.Collections.ObjectModel;
  using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OMniX.Core.Contracts.Entities;
using OMniX.Core.Contracts.Services;
using OMniX.Core.GamesService;
using OMniX.Core.GamesService.Interfaces;
using OMniX.Core.Helpers;
using OMniX.Core.Services;
using OMniX.Core.Services.GameBanana;
using OMniX.Core.Services.GameBanana.Models;
using OMniX.WinUI.Services.ModHandling;
using OMniX.WinUI.Services.Notifications;
using Microsoft.UI.Dispatching;
using Serilog;

namespace OMniX.WinUI.ViewModels.ModPageViewModels;

public partial class ModPageVM : ObservableRecipient
{
    private readonly GameBananaCoreService _gameBananaCoreService = App.GetService<GameBananaCoreService>();
    private readonly ISkinManagerService _skinManagerService = App.GetService<ISkinManagerService>();
    private readonly ModNotificationManager _modNotificationManager = App.GetService<ModNotificationManager>();
    private readonly NotificationManager _notificationManager = App.GetService<NotificationManager>();
    private readonly ModInstallerService _modInstallerService = App.GetService<ModInstallerService>();
    private readonly ArchiveService _archiveService = App.GetService<ArchiveService>();
    private readonly IArchivePasswordPromptService _archivePasswordPromptService =
        App.GetService<IArchivePasswordPromptService>();

    private readonly DispatcherQueue _dispatcherQueue;
    private ICharacterModList _characterModList = null!;
    /// <summary>点卡片时带过来的默认安装目标；商店允许为 null（查看与安装解耦），详情页内再选。</summary>
    private readonly IModdableObject? _moddableObject;
    private readonly WindowEx _window;
    private List<ModFileInfo> _modFiles = new();
    private GbModId _gbModId = null!;
    private readonly CancellationToken _ct;

    private ModPageInfo? _modPageInfo;

    [ObservableProperty] private string _initializing = "true";

    [ObservableProperty] private string _modName = string.Empty;

    [ObservableProperty] private Uri _modPage = new("https://gamebanana.com/");

    [ObservableProperty] private Uri? _characterModListPath = null;

    [ObservableProperty] private bool _isOpenDownloadButtonEnabled = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand), nameof(StartDownloadCommand),
        nameof(StartInstallCommand))]
    private bool _isWindowBusy = false;

    public bool IsNotBusy => !IsWindowBusy;


    public readonly ObservableCollection<ModFileInfoVm> ModFileInfos = new();

    /// <summary>安装目标角色可选列表（当前游戏的全部可装角色/NPC/物件）。</summary>
    public ObservableCollection<IModdableObject> InstallTargets { get; } = new();

    /// <summary>
    ///     二开：下拉显示层。全部角色表（不再只按当前物件分类），已启用在前、
    ///     未启用在后带「（未启用）」标注 —— 之前下拉一大半是卜灵/西格莉卡这类
    ///     未实装角色的音译名，用户根本分不清哪个是真实角色。
    /// </summary>
    public ObservableCollection<InstallTargetOption> InstallTargetOptions { get; } = new();

    /// <summary>二开：Timbre 式选择器过滤列表（Flyout 里搜索框驱动）。</summary>
    public ObservableCollection<InstallTargetOption> FilteredInstallTargetOptions { get; } = new();

    /// <summary>选择器搜索词。</summary>
    [ObservableProperty] private string _targetFilter = string.Empty;

    partial void OnTargetFilterChanged(string value) => RebuildFilteredTargets();

    private void RebuildFilteredTargets()
    {
        FilteredInstallTargetOptions.Clear();
        foreach (var option in InstallTargetOptions)
        {
            if (TargetFilter.IsNullOrEmpty() ||
                option.Display.Contains(TargetFilter, StringComparison.OrdinalIgnoreCase))
            {
                FilteredInstallTargetOptions.Add(option);
            }
        }

        OnPropertyChanged(nameof(TargetCountText));
    }

    /// <summary>选择器按钮上的当前角色名。</summary>
    public string SelectedTargetDisplay =>
        SelectedInstallTargetOption?.Display ?? "选择角色";

    /// <summary>选择器列表头部的数量文本。</summary>
    public string TargetCountText => $"{FilteredInstallTargetOptions.Count} 个角色";

    [ObservableProperty] private InstallTargetOption? _selectedInstallTargetOption;

    [ObservableProperty] private IModdableObject? _selectedInstallTarget;

    partial void OnSelectedInstallTargetOptionChanged(InstallTargetOption? value)
    {
        OnPropertyChanged(nameof(SelectedTargetDisplay));
        if (value is not null && !ReferenceEquals(SelectedInstallTarget, value.Moddable))
        {
            SelectedInstallTarget = value.Moddable;
        }
    }

    /// <summary>按对象找回下拉选项（AutoDetect / 记忆匹配后同步显示）。</summary>
    private void SyncSelectedOption(IModdableObject? target)
    {
        SelectedInstallTarget = target;
        SelectedInstallTargetOption = target is null
            ? null
            : InstallTargetOptions.FirstOrDefault(o => ReferenceEquals(o.Moddable, target));
    }

    /// <summary>兜底匹配到的角色可能不在下拉里（未启用的），补插到最前并同步显示层。</summary>
    private void EnsureTargetInOptions(IModdableObject target)
    {
        if (InstallTargets.All(t => !t.Equals(target)))
        {
            InstallTargets.Insert(0, target);
            InstallTargetOptions.Insert(0, new InstallTargetOption(
                target.DisplayName ?? target.InternalName.Id, target, true));
        }
    }

    /// <summary>识别状态提示（自动匹配成功 / 需手动选择）。</summary>
    [ObservableProperty] private string _detectStatusText = string.Empty;

    /// <summary>网页面包屑文本（如 Skins › Suoming），对齐 gamebanana.com 页头。</summary>
    public string BreadcrumbText =>
        string.IsNullOrWhiteSpace(SuperCategoryText)
            ? string.Empty
            : $"{SuperCategoryText} › {CategoryText}";

    [ObservableProperty] private string _superCategoryText = string.Empty;
    [ObservableProperty] private string _categoryText = string.Empty;

    partial void OnSuperCategoryTextChanged(string value) =>
        OnPropertyChanged(nameof(BreadcrumbText));

    partial void OnCategoryTextChanged(string value) =>
        OnPropertyChanged(nameof(BreadcrumbText));

    /// <summary>当前正在下载的文件名（无下载时为空）。</summary>
    [ObservableProperty] private string? _currentDownloadFile;

    // 二开：原生画廊与统计（替代空白 WebView 主视图）
    [ObservableProperty] private string _statsText = string.Empty;

    /// <summary>作者行（作者：xxx，来自 ProfilePage 的 _aSubmitter）。</summary>
    [ObservableProperty] private string _authorText = string.Empty;

    [ObservableProperty] private IReadOnlyList<Uri> _previewThumbs = [];

    /// <summary>缩略条（字节下载解码后的 220 宽图，与 PreviewThumbs 同序）。</summary>
    public ObservableCollection<PreviewThumbVm> PreviewThumbItems { get; } = new();

    // 二开：右下角画廊指示条（Timbre 式小横条，点击切图 + 「第 x / n」文本）
    [ObservableProperty] private int _currentPreviewIndex;

    public int PreviewCount => PreviewThumbItems.Count;

    public string PreviewIndexText =>
        PreviewCount == 0 ? string.Empty : $"第 {CurrentPreviewIndex + 1} / {PreviewCount} 张";

    partial void OnCurrentPreviewIndexChanged(int value) =>
        OnPropertyChanged(nameof(PreviewIndexText));

    /// <summary>已解码的主图（本机 XAML 内建网络下载不通，必须经 HttpClient 拉字节解码）。</summary>
    [ObservableProperty] private Microsoft.UI.Xaml.Media.ImageSource? _previewImage;

    [ObservableProperty] private bool _isPreviewLoading;

    /// <summary>画廊有没有图可显示（没有就退回「在浏览器打开」的占位）。</summary>
    public bool HasPreview => PreviewImage is not null;

    /// <summary>
    ///     WindowEx 根级 XAML 不能用带 Converter 的 x:Bind（生成器报 FrameworkElement 转换错误），
    ///     可见性一律由 VM 直出 Visibility 属性。
    /// </summary>
    public Microsoft.UI.Xaml.Visibility HasPreviewVisibility =>
        PreviewImage is null
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>无图占位的可见性（同上，避免赌转换器的 invert 参数行为）。</summary>
    public Microsoft.UI.Xaml.Visibility NoPreviewVisibility =>
        PreviewImage is null
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnPreviewImageChanged(Microsoft.UI.Xaml.Media.ImageSource? value)
    {
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(HasPreviewVisibility));
        OnPropertyChanged(nameof(NoPreviewVisibility));
    }

    private int _previewLoadGeneration;

    /// <summary>滚轮 / 方向键：切上一张或下一张。刻意不走命令 —— AsyncRelayCommand
    /// 默认禁止并发，快速滚动时后续 Execute 会被静默吞掉。</summary>
    public void StepPreview(int delta)
    {
        if (delta == 0 || PreviewThumbs.Count < 2)
        {
            return;
        }

        var count = PreviewThumbs.Count;
        var next = (CurrentPreviewIndex + (delta > 0 ? -1 : 1) + count) % count;
        _ = SelectPreviewAsync(PreviewThumbs[next]);
    }

    /// <summary>缩略条点击 → 下载同编号的 530 变体并切主图。</summary>
    [RelayCommand]
    private async Task SelectPreviewAsync(Uri? thumb)
    {
        if (thumb is null)
        {
            return;
        }

        // 快速滚轮 / 连点缩略图时只让最后一次生效，防止晚到的旧图盖住新图
        var generation = ++_previewLoadGeneration;

        // 缩略地址是 220 变体，主图用同编号的 530 变体；找不到就原样显示
        var index = -1;
        for (var i = 0; i < PreviewThumbs.Count; i++)
        {
            if (PreviewThumbs[i] == thumb)
            {
                index = i;
                break;
            }
        }

        var target = index >= 0 && index < _previewMediumList.Count
            ? _previewMediumList[index]
            : thumb;

        IsPreviewLoading = true;
        try
        {
            var image = await LoadPreviewAsync(target).ConfigureAwait(true);
            if (generation != _previewLoadGeneration)
            {
                return;
            }

            PreviewImage = image;
            SetCurrentPreview(index >= 0 ? index : 0);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "画廊主图加载失败：{Url}", target);
        }
        finally
        {
            if (generation == _previewLoadGeneration)
            {
                IsPreviewLoading = false;
            }
        }
    }

    /// <summary>标记当前图（指示条高亮 + 「第 x / n」文本）。</summary>
    private void SetCurrentPreview(int index)
    {
        for (var i = 0; i < PreviewThumbItems.Count; i++)
        {
            PreviewThumbItems[i].IsCurrent = i == index;
        }

        CurrentPreviewIndex = index;
    }

    /// <summary>底部主按钮「安装」：直接装第一个文件（多数 mod 只有一个包）。</summary>
    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private async Task InstallFirstFileAsync()
    {
        var first = ModFileInfos.FirstOrDefault();
        if (first is null)
        {
            return;
        }

        await StartInstallCommand.ExecuteAsync(first);
    }

    private IReadOnlyList<Uri> _previewMediumList = [];

    /// <summary>后台逐张下载 220 缩略图（下载完一张刷一张，不用等全部）。</summary>
    private async Task LoadPreviewThumbsAsync()
    {
        foreach (var thumb in PreviewThumbs)
        {
            try
            {
                var bytes = await _gameBananaCoreService.DownloadImageAsync(thumb.ToString()).ConfigureAwait(true);
                var image = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 120 };
                using var stream = new MemoryStream(bytes).AsRandomAccessStream();

                // SetSourceAsync 返回 WinRT IAsyncAction（不是 Task，没有 ConfigureAwait）
                await image.SetSourceAsync(stream);
                PreviewThumbItems.Add(new PreviewThumbVm(thumb, image));
                OnPropertyChanged(nameof(PreviewCount));
                OnPropertyChanged(nameof(PreviewIndexText));

                // 首张就绪时若无选中态，标记为当前（主图加载用的就是第一张）
                if (PreviewThumbItems.Count == 1 && CurrentPreviewIndex == 0)
                {
                    SetCurrentPreview(0);
                }
            }
            catch (Exception e)
            {
                // 单张缩略失败就跳过，不影响画廊其它图
                _logger.Warning(e, "画廊缩略图加载失败：{Url}", thumb);
            }
        }
    }

    private async Task<Microsoft.UI.Xaml.Media.ImageSource?> LoadPreviewAsync(Uri url)
    {
        var bytes = await _gameBananaCoreService.DownloadImageAsync(url.ToString()).ConfigureAwait(true);
        var image = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 900 };
        using var stream = new MemoryStream(bytes).AsRandomAccessStream();
        await image.SetSourceAsync(stream);
        return image;
    }

    /// <summary>当前下载进度（0-100）。</summary>
    [ObservableProperty] private int _currentDownloadProgress;

    /// <summary>底部全局下载进度条可见性。</summary>
    public Microsoft.UI.Xaml.Visibility DownloadingVisibility =>
        CurrentDownloadFile is null
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;

    partial void OnCurrentDownloadFileChanged(string? value) =>
        OnPropertyChanged(nameof(DownloadingVisibility));

    private readonly ILogger _logger = App.GetService<ILogger>().ForContext<ModUpdateVM>();

    /// <summary>
    ///     二开：宿主窗口可空 —— 详情页现在既可以从独立窗口打开（窗口传 null 之外的实例），
    ///     也可以内嵌在商店页 overlay 里（window=null，关闭走 CloseRequested 事件）。
    /// </summary>
    public event Action? CloseRequested;

    public ModPageVM(Uri modPage, IModdableObject? moddableObject, WindowEx? window, CancellationToken ctsToken)
    {
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _moddableObject = moddableObject;
        ModPage = modPage;
        _window = window;
        if (_window is not null)
        {
            _window.Title = App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_DownloadTitle", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_DownloadTitle", "下载 Mod 文件"));
        }

        _ct = ctsToken;
        Initialize();
    }

    private async void Initialize()
    {
        try
        {
            await InternalInitialize();
            Initializing = "false";
        }
        catch (OperationCanceledException)
        {
            RequestClose();
        }
        catch (Exception e)
        {
            await LogErrorAndClose(e);
        }
    }

    /// <summary>窗口模式关窗，内嵌模式通知宿主收起 overlay。</summary>
    private void RequestClose()
    {
        if (_window is not null)
        {
            _window.Close();
        }
        else
        {
            CloseRequested?.Invoke();
        }
    }


    private async Task InternalInitialize()
    {
        IsWindowBusy = true;

        if (GameBananaUrlHelper.TryGetModIdFromUrl(ModPage, out var modId))
            _gbModId = modId;
        else
            await LogErrorAndClose(new InvalidGameBananaUrlException($"Invalid GameBanana url: {ModPage}"));

        PopulateInstallTargets();

        if (!await _gameBananaCoreService.HealthCheckAsync(_ct))
        {
            await LogErrorAndClose(
                new InvalidOperationException("Failed to get mod page info, GameBanana Api is not available"));
            return;
        }

        using (var _ = IgnorePollyLimiterScope.Ignore())
        {
            _modPageInfo = await _gameBananaCoreService.GetModProfileAsync(_gbModId, _ct);
        }

        if (_modPageInfo is null)
        {
            await LogErrorAndClose(new InvalidOperationException("Failed to get mod page info, mod does not exist"));
            return;
        }

        if (_window is not null)
        {
            _window.Title = $"安装 Mod：{_modPageInfo.ModName}";
        }
        ModName = _modPageInfo.ModName ?? string.Empty;
        AuthorText = string.IsNullOrWhiteSpace(_modPageInfo.AuthorName)
            ? string.Empty
            : $"作者：{_modPageInfo.AuthorName}";

        // 按网页面包屑的分类名自动识别角色（识别不到保持传入对象，可手动改）
        SuperCategoryText = _modPageInfo.SuperCategoryName ?? "";
        CategoryText = _modPageInfo.CategoryName ?? "";
        AutoDetectInstallTarget();

        // 二开：统计行与原生画廊数据
        StatsText = $"{_modPageInfo.ViewCountText} 浏览 · {_modPageInfo.LikeCountText} 点赞 · {_modPageInfo.DownloadCountText} 下载";
        PreviewThumbs = _modPageInfo.PreviewThumbs;
        _previewMediumList = _modPageInfo.PreviewMedium;
        _ = LoadPreviewThumbsAsync();

        // 首张主图：字节数下载 + 解码（XAML 内建下载在本机不通）
        var first = _modPageInfo.PreviewMedium.FirstOrDefault()
            ?? _modPageInfo.PreviewImages.FirstOrDefault();
        if (first is not null)
        {
            IsPreviewLoading = true;
            try
            {
                PreviewImage = await LoadPreviewAsync(first).ConfigureAwait(true);
            }
            catch (Exception e)
            {
                _logger.Warning(e, "画廊首图加载失败：{Url}", first);
            }
            finally
            {
                IsPreviewLoading = false;
            }
        }

        _modFiles = _modPageInfo.Files.ToList();

        foreach (var modFile in _modFiles)
        {
            var vm = new ModFileInfoVm(modFile, StartDownloadCommand, StartInstallCommand)
            {
                IsBusy = true
            };
            ModFileInfos.Add(vm);
            await InitializeModFileVmAsync(vm);
        }

        IsWindowBusy = false;
    }

    /// <summary>
    ///     二开：装填安装目标。不再按当前物件的分类取（「Others」分类下会只列
    ///     自定义物件，莉莉这种真角色反而匹配不上）—— 固定拉全游戏角色表；
    ///     已启用在前、未启用在后带标注，当前传入对象确保在列。
    /// </summary>
    private void PopulateInstallTargets()
    {
        var gameService = App.GetService<IGameService>();
        var enabledTargets = new List<IModdableObject>();
        var disabledTargets = new List<IModdableObject>();

        try
        {
            // 角色分类（装皮肤类 mod 的默认落点）；拿不到再退回当前物件的分类。
            // ModCategory 用全限定 —— 本文件某个 using 里有同名符号遮蔽了枚举
            var characterCategory = gameService.GetCategories()
                .FirstOrDefault(c => c.ModCategory == OMniX.Core.GamesService.ModCategory.Character)
                ?? (_moddableObject is not null
                    ? gameService.GetCategories().FirstOrDefault(c => c.ModCategory == _moddableObject.ModCategory.ModCategory)
                    : null);

            if (characterCategory is not null)
            {
                enabledTargets.AddRange(gameService.GetModdableObjects(characterCategory, GetOnly.Enabled));
                disabledTargets.AddRange(gameService.GetModdableObjects(characterCategory, GetOnly.Disabled));
            }
            else if (_moddableObject is not null)
            {
                enabledTargets.AddRange(gameService.GetModdableObjects(_moddableObject.ModCategory, GetOnly.Enabled));
                disabledTargets.AddRange(gameService.GetModdableObjects(_moddableObject.ModCategory, GetOnly.Disabled));
            }
        }
        catch (Exception e)
        {
            _logger.Warning(e, "加载安装目标角色列表失败");
            if (_moddableObject is not null)
            {
                enabledTargets.Add(_moddableObject);
            }
        }

        foreach (var target in enabledTargets.Concat(disabledTargets))
        {
            if (InstallTargets.All(t => !t.Equals(target)))
            {
                InstallTargets.Add(target);
                InstallTargetOptions.Add(new InstallTargetOption(
                    target.DisplayName ?? target.InternalName.Id,
                    target,
                    disabledTargets.Contains(target)));
            }
        }

        // 当前传入对象（点卡片进来时的角色/物件）必须在列
        if (_moddableObject is not null && InstallTargets.All(t => !t.Equals(_moddableObject)))
        {
            InstallTargets.Insert(0, _moddableObject);
            InstallTargetOptions.Insert(0, new InstallTargetOption(
                _moddableObject.DisplayName ?? _moddableObject.InternalName.Id, _moddableObject, false));
        }

        // 商店允许不带角色直接查看详情：此时自动选角色表第一项作为默认安装目标，
        // 用户仍可在详情页顶部的角色选择器里改。选中会顺带初始化 _characterModList。
        if (InstallTargets.Count > 0)
        {
            SyncSelectedOption(_moddableObject ?? InstallTargets[0]);
        }

        RebuildFilteredTargets();
    }

    /// <summary>
    ///     用网页分类名（如 Suoming）匹配安装目标：InternalName / Keys（json 别名）/
    ///     显示名三通道精确匹配（忽略大小写空格），退化前后缀；还不中就按
    ///     InternalName 全量查（含未启用角色，锁暝这类新角色常被禁用过滤掉）。
    /// </summary>
    private void AutoDetectInstallTarget()
    {
        var gbName = _modPageInfo?.CategoryName;
        if (string.IsNullOrWhiteSpace(gbName))
        {
            SyncSelectedOption(_moddableObject ?? InstallTargets.FirstOrDefault());
            DetectStatusText = string.Empty;
            return;
        }

        var normalized = NormalizeName(gbName);
        var target = MatchTarget(normalized);

        if (target is null)
        {
            try
            {
                if (App.GetService<IGameService>()
                        .GetCharacterByIdentifier(gbName, includeDisabledCharacters: true) is { } character)
                {
                    EnsureTargetInOptions(character);
                    target = character;
                }
            }
            catch (Exception e)
            {
                _logger.Warning(e, "按 InternalName 兜底匹配角色失败");
            }
        }

        // 自动识别失败时查安装记忆：这个 mod 或同网页分类以前手动选过/装过 → 直接带上
        var fromMemory = false;
        if (target is null)
        {
            var remembered = GbInstallTargetMemory.Lookup(_gbModId?.ModId, normalized);
            if (remembered is not null && ResolveRememberedTarget(remembered) is { } rememberedTarget)
            {
                EnsureTargetInOptions(rememberedTarget);
                target = rememberedTarget;
                fromMemory = true;
            }
        }

        SyncSelectedOption(target ?? _moddableObject ?? InstallTargets.FirstOrDefault());
        DetectStatusText = target is not null
            ? fromMemory
                ? $"已按上次安装记忆匹配到角色「{target.DisplayName}」，可手动更改"
                : $"已按网页分类「{gbName}」识别到角色「{target.DisplayName}」，可手动更改"
            : $"网页分类「{gbName}」未匹配到角色，请手动选择";
    }

    /// <summary>按记忆里的目标名（InternalName/ModFilesName）找回角色对象。</summary>
    private IModdableObject? ResolveRememberedTarget(string rememberedName)
    {
        var byList = InstallTargets.FirstOrDefault(t =>
            NormalizeName(TargetName(t)) == NormalizeName(rememberedName));
        if (byList is not null)
        {
            return byList;
        }

        try
        {
            // 记忆的角色可能未启用被过滤（锁暝这类），全量查兜底
            return App.GetService<IGameService>()
                .GetCharacterByIdentifier(rememberedName, includeDisabledCharacters: true);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "按安装记忆找回角色失败: {Name}", rememberedName);
            return null;
        }
    }

    private IModdableObject? MatchTarget(string normalized)
    {
        var exact = InstallTargets.FirstOrDefault(t =>
            NormalizeName(TargetName(t)) == normalized
            || (t is ICharacter character && character.Keys.Any(k => NormalizeName(k) == normalized))
            || NormalizeName(t.DisplayName) == normalized);
        if (exact is not null)
        {
            return exact;
        }

        // 前后缀退化：应对 GB 复合分类名（如 "Yangyang: Xuanling"）
        return InstallTargets.FirstOrDefault(t =>
            TargetName(t) is { Length: > 0 } name
            && (normalized.StartsWith(NormalizeName(name), StringComparison.Ordinal)
                || NormalizeName(name).StartsWith(normalized, StringComparison.Ordinal)));
    }

    private static string TargetName(IModdableObject target) =>
        target is ICharacter character ? character.InternalName.ToString() : target.ModFilesName;

    private static string NormalizeName(string name) =>
        name.Replace(" ", "").Replace("-", "").Replace("_", "").ToLowerInvariant();

    partial void OnSelectedInstallTargetChanged(IModdableObject? value)
    {
        if (value is null)
        {
            return;
        }

        try
        {
            _characterModList = _skinManagerService.GetCharacterModList(value);
            CharacterModListPath = new Uri(_characterModList.AbsModsFolderPath);
        }
        catch (Exception e)
        {
            _logger.Warning(e, "切换安装目标失败");
        }
    }

    private Task LogErrorAndClose(Exception e)
    {
        _logger.Error(e, App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_ReadUpdateFailed", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_ReadUpdateFailed", "读取 Mod 更新信息失败")));
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            App.GetService<NotificationManager>().ShowNotification(App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_ReadUpdateFailed", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_ReadUpdateFailed", "读取 Mod 更新信息失败")),
                e.Message, TimeSpan.FromSeconds(10));
        });
        RequestClose();
        return Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private Task CloseAsync()
    {
        RequestClose();
        return Task.CompletedTask;
    }


    private async Task InitializeModFileVmAsync(ModFileInfoVm fileInfoVm)
    {
        ArgumentNullException.ThrowIfNull(fileInfoVm);

        var existingArchive = await _gameBananaCoreService.GetLocalModArchiveByMd5HashAsync(fileInfoVm.Md5Hash, _ct);

        _dispatcherQueue.TryEnqueue(() =>
        {
            if (existingArchive is not null)
            {
                fileInfoVm.Status = ModFileInfoVm.InstallStatus.Downloaded;
                fileInfoVm.DownloadProgress = 100;
                fileInfoVm.ArchiveFile = new FileInfo(existingArchive.FullName);
            }

            fileInfoVm.IsBusy = false;
        });
    }

    private bool CanStartDownload(ModFileInfoVm? fileInfoVm)
    {
        if (fileInfoVm is null)
            return false;

        var anyOtherDownloading = ModFileInfos.Any(x =>
            fileInfoVm.FileId != x.FileId && x.Status == ModFileInfoVm.InstallStatus.Downloading);

        var canDownload = IsNotBusy && !fileInfoVm.IsBusy && fileInfoVm.Status == ModFileInfoVm.InstallStatus.NotStarted
                          && !anyOtherDownloading && fileInfoVm.ArchiveFile is null &&
                          !fileInfoVm.ModId.IsNullOrEmpty() && !fileInfoVm.FileId.IsNullOrEmpty();


        return canDownload;
    }

    [RelayCommand(CanExecute = nameof(CanStartDownload))]
    private async Task StartDownload(ModFileInfoVm fileInfoVm)
    {
        try
        {
            fileInfoVm.Status = ModFileInfoVm.InstallStatus.Downloading;
            fileInfoVm.IsBusy = true;

            var identifier = new GbModFileIdentifier(new GbModId(fileInfoVm.ModId), new GbModFileId(fileInfoVm.FileId));

            // 进度同时喂给卡片和底部全局进度条
            var combinedProgress = new Progress<int>(p =>
            {
                fileInfoVm.DownloadProgress = p;
                CurrentDownloadFile = fileInfoVm.FileName;
                CurrentDownloadProgress = p;
            });

            var archivePath =
                await Task.Run(() => _gameBananaCoreService.DownloadModAsync(identifier, combinedProgress, _ct),
                    _ct);

            fileInfoVm.ArchiveFile = new FileInfo(archivePath);
            fileInfoVm.Status = ModFileInfoVm.InstallStatus.Downloaded;
        }
        catch (Exception) when (_ct.IsCancellationRequested)
        {
            Reset();
        }
        catch (Exception e)
        {
            _logger.Error(e, App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_DownloadFailed", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_DownloadFailed", "下载 Mod 文件失败")));

            _notificationManager.ShowNotification(App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_DownloadFailed", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_DownloadFailed", "下载 Mod 文件失败")),
                e.Message, TimeSpan.FromSeconds(10));

            Reset();
        }
        finally
        {
            fileInfoVm.IsBusy = false;
            CurrentDownloadFile = null;
        }

        void Reset()
        {
            fileInfoVm.Status = ModFileInfoVm.InstallStatus.NotStarted;
            fileInfoVm.ArchiveFile = null;
            fileInfoVm.DownloadProgress = 0;
        }
    }

    private bool CanInstall(ModFileInfoVm? fileInfoVm)
    {
        if (fileInfoVm is null)
            return false;

        var anyOtherInstalling = ModFileInfos.Any(x =>
            fileInfoVm.FileId != x.FileId && x.Status == ModFileInfoVm.InstallStatus.Installing);

        // 没有安装目标时只让浏览/下载可用，不允许安装（详情页顶部可选角色）
        var canInstall = SelectedInstallTarget is not null && IsNotBusy && !fileInfoVm.IsBusy &&
                         fileInfoVm.Status == ModFileInfoVm.InstallStatus.Downloaded &&
                         !anyOtherInstalling && fileInfoVm.ArchiveFile is not null;

        return canInstall;
    }


    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task StartInstall(ModFileInfoVm fileInfoVm)
    {
        IsWindowBusy = true;
        fileInfoVm.IsBusy = true;

        fileInfoVm.Status = ModFileInfoVm.InstallStatus.Installing;

        try
        {
            var result = await Task.Run(async () =>
            {
                // 压缩包加密时会弹窗要求输入密码
                var modFolder = await ArchiveExtractionHelper.ExtractWithPasswordPromptAsync(
                    _archiveService,
                    _archivePasswordPromptService,
                    _logger,
                    fileInfoVm.ArchiveFile!.FullName,
                    App.GetUniqueTmpFolder().FullName,
                    _window);

                var archiveNameSections = Path.GetFileName(modFolder.Name).Split(ModArchiveRepository.Separator);
                if (archiveNameSections.Length != 4)
                    throw new InvalidArchiveNameFormatException();

                var modFolderName = archiveNameSections[0];
                var modFolderExt = Path.GetExtension(modFolder.Name);

                var modFolderParent = modFolder.Parent!;

                var zipRoot = Directory.CreateDirectory(Path.Combine(modFolderParent.FullName, "ArchiveRoot"));

                modFolder.MoveTo(Path.Combine(zipRoot.FullName, $"{modFolderName}{modFolderExt}"));

                var modUrl = _modPageInfo?.ModPageUrl;

                using var task = await _modInstallerService.StartModInstallationAsync(zipRoot, _characterModList,
                    setup: options =>
                    {
                        options.ModUrl = modUrl;
                    }).ConfigureAwait(false);

                return await task.WaitForCloseAsync(_ct).ConfigureAwait(false);
            }, _ct);

            if (result.CloseReason == CloseRequestedArgs.CloseReasons.Error)
            {
                if (result.Exception is not null)
                {
                    throw new Exception("An error occured during mod install, see logs and inner exception",
                        result.Exception);
                }

                throw new Exception("An error occured during mod install, see logs");
            }

            if (result.CloseReason == CloseRequestedArgs.CloseReasons.Canceled)
            {
                fileInfoVm.Status = ModFileInfoVm.InstallStatus.Downloaded;
                return;
            }

            fileInfoVm.Status = ModFileInfoVm.InstallStatus.Installed;

            // 记住这次的安装目标：同 mod / 同网页分类下次自动匹配
            var rememberedTarget = SelectedInstallTarget ?? _moddableObject ?? InstallTargets.FirstOrDefault();
            if (rememberedTarget is not null)
            {
                GbInstallTargetMemory.Remember(
                    _gbModId?.ModId,
                    NormalizeName(_modPageInfo?.CategoryName ?? string.Empty),
                    TargetName(rememberedTarget));
            }
        }
        catch (TaskCanceledException)
        {
            fileInfoVm.Status = ModFileInfoVm.InstallStatus.Downloaded;
        }
        catch (Exception e)
        {
            _logger.Error(e, App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_InstallFailed", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_InstallFailed", "安装 Mod 文件失败")));

            _notificationManager.ShowNotification(App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_InstallFailed", App.GetService<ILanguageLocalizer>().GetLocalizedStringOrDefault("/ModList/Mp_InstallFailed", "安装 Mod 文件失败")),
                e.InnerException?.Message ?? e.Message, TimeSpan.FromSeconds(10));

            fileInfoVm.Status = ModFileInfoVm.InstallStatus.Downloaded;
        }
        finally
        {
            IsWindowBusy = false;
            fileInfoVm.IsBusy = false;
        }
    }
}

/// <summary>
///     画廊缩略条的一项：220 宽缩略图 + 原地址（点击换主图用）。
///     二开：可通知类（右下角指示条需要 IsCurrent 高亮当前图）。
/// </summary>
public sealed class PreviewThumbVm : ObservableObject
{
    public Uri Url { get; }

    public Microsoft.UI.Xaml.Media.ImageSource? Image { get; }

    private bool _isCurrent;

    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public PreviewThumbVm(Uri url, Microsoft.UI.Xaml.Media.ImageSource? image)
    {
        Url = url;
        Image = image;
    }
}

/// <summary>
///     安装目标下拉项：显示名（未启用带标注）+ 真实对象。
/// </summary>
public sealed record InstallTargetOption(string Display, IModdableObject Moddable, bool IsDisabled)
{
    public override string ToString() => IsDisabled ? $"{Display}（未启用）" : Display;
}