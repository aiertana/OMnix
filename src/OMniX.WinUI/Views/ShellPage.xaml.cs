using Windows.System;
using CommunityToolkitWrapper;
using OMniX.Core.Contracts.Services;
using OMniX.Core.GamesService;
using OMniX.WinUI.Contracts.Services;
using OMniX.WinUI.Helpers;
using OMniX.WinUI.Helpers.Xaml;
using OMniX.WinUI.Services;
using OMniX.WinUI.Services.AppManagement;
using OMniX.WinUI.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace OMniX.WinUI.Views;

public sealed partial class ShellPage : Page
{
    public ShellViewModel ViewModel { get; }

    public ShellPage(ShellViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();

        ViewModel.NavigationService.Frame = NavigationFrame;
        ViewModel.NavigationViewService.Initialize(NavigationViewControl);

        NavigationViewControl.IsPaneOpen = true;


        // TODO: Set the title bar icon by updating /Assets/WindowIcon.ico.
        // A custom title bar is required for full window theme and Mica support.
        // https://docs.microsoft.com/windows/apps/develop/title-bar?tabs=winui3#full-customization
        App.MainWindow.ExtendsContentIntoTitleBar = true;
        App.MainWindow.SetTitleBar(AppTitleBar);
        App.MainWindow.Activated += MainWindow_Activated;
        // 二开：商城密钥壳。启动时按标记决定这一项显示「Mod 安装」还是
        // 「GameBanana」；窗口每次被激活也刷一次，用户点完密钥 exe 切回来
        // 就能立刻看到变化，不必重启管理器。
        RefreshStoreNavGate();
        AppTitleBarText.Text = ResourceExtensions.GetLocalized("AppDisplayName");
#if DEBUG
        AppTitleBarText.Text += " - DEBUG";
#endif
        KeyDown += GlobalKeyHandler_Invoked;
        PointerPressed += GlobalMouseHandler_Invoked;

        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ShellViewModel.IsNotFirstTimeStartupPage))
                UpdateTitleBarMargin();
        };
        UpdateTitleBarMargin();

        Loaded += (sender, args) =>
        {
            var bindings = new Binding()
            {
                Source = ViewModel,
                Path = new PropertyPath(nameof(ViewModel.SettingsInfoBadgeOpacity)),
                Mode = BindingMode.OneWay
            };

            var settingsItem = (NavigationViewItem)NavigationViewControl.SettingsItem;
            var infoBadge = new InfoBadge() { Opacity = 0, Value = 1 };
            settingsItem.InfoBadge = infoBadge;


            BindingOperations.SetBinding(settingsItem.InfoBadge, OpacityProperty, bindings);

            // 内建的「设置」项文案由 WinUI 自己按系统语言填，且会连 AutomationProperties.Name 一起设，
            // 所以两个都要覆盖，并且要等 NavigationView 把模板铺完（延后一拍）再改。
            DispatcherQueue.TryEnqueue(() =>
            {
                var label = App.GetService<ILanguageLocalizer>()
                    .GetLocalizedStringOrDefault("/ShellUi/Shell_NavSettings", "设置");

                settingsItem.Content = label;
                AutomationProperties.SetName(settingsItem, label);
            });

            Bindings.Update();
        };

        ViewModel.GameService.Initialized += GameServiceOnInitialized;

        // 没配 Mod 目录时 GameService 不会在启动处理器里初始化，
        // 但导航项（角色列表等）是在 Initialized 事件里挂上去的 —— 这里补一次，
        // 必须在订阅之后，否则事件已经放过了，左侧就少一截菜单。
        if (!ViewModel.GameService.IsInitialized)
            _ = EnsureGameServiceForNavigationAsync();

#if RELEASE
        // Hide debug menu in release mode
        DebugItem.Visibility = Visibility.Collapsed;

#endif
    }

    /// <summary>
    ///     二开：分类导航项文案。分类数据里存的是中文（逻辑代码也在用），
    ///     所以只在界面上按当前语言换成对应文案。
    /// </summary>
    private static string ResolveCategoryLabel(ICategory category)
    {
        var localizer = App.GetService<ILanguageLocalizer>();

        if (category.InternalName.Id.Equals("OpenWorld", StringComparison.OrdinalIgnoreCase))
            return localizer.GetLocalizedStringOrDefault("/ShellUi/Shell_NavOpenWorld", "大世界");

        return category.ModCategory switch
        {
            ModCategory.Character => localizer.GetLocalizedStringOrDefault("/ShellUi/Shell_NavCharacterList", "角色列表"),
            ModCategory.NPC => localizer.GetLocalizedStringOrDefault("/ShellUi/Shell_NavNpcList", "NPC 列表"),
            ModCategory.Object => localizer.GetLocalizedStringOrDefault("/ShellUi/Shell_NavObjectList", "物件列表"),
            ModCategory.Weapons => localizer.GetLocalizedStringOrDefault("/ShellUi/Shell_NavWeaponList", "武器列表"),
            _ => category.DisplayNamePlural
        };
    }

    private async Task EnsureGameServiceForNavigationAsync()
    {
        try
        {
            var selectedGameService = App.GetService<SelectedGameService>();
            var localSettings = App.GetService<ILocalSettingsService>();
            var dataRoot = App.GetService<GameDataRootService>();
            var selected = await selectedGameService.GetSelectedGameAsync();

            await ViewModel.GameService.InitializeAsync(new InitializationOptions
            {
                AssetsDirectory = GameAssetsLocator.Resolve(dataRoot, selected),
                LocalSettingsDirectory = localSettings.ApplicationDataFolder,
                GameId = GameConfigSchemas.ToGameId(selected)
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"角色导航初始化失败: {ex.Message}");
        }
    }

    private void GameServiceOnInitialized(object? sender, EventArgs e)
    {
        App.MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            // 首页保持在侧栏第一项，角色分类从索引 1 开始插入
            var categories = ViewModel.GameService.GetCategories();

            // 二开：「物件列表 / 武器列表」合并成一个「大世界」入口。
            // 数据层不动，卡片各自的分类仍是 Object / Weapons，所以 Mod 归档目录不变。
            var navCategories = new List<ICategory>();
            var mergedAdded = false;
            foreach (var category in categories)
            {
                if (category.ModCategory is ModCategory.Object or ModCategory.Weapons)
                {
                    if (!mergedAdded)
                    {
                        navCategories.Add(OMniX.Core.GamesService.Models.Category.CreateForOpenWorld());
                        mergedAdded = true;
                    }

                    continue;
                }

                navCategories.Add(category);
            }

            var index = 1;
            foreach (var category in navCategories)
            {
                var categoryViewItem = new NavigationViewItem()
                {
                    Content = ResolveCategoryLabel(category),
                    Tag = category.InternalName.Id
                };
                NavigationHelper.SetNavigateToParameter(categoryViewItem, category);
                NavigationHelper.SetNavigateTo(categoryViewItem, typeof(CharactersViewModel).FullName!);


                switch (category.ModCategory)
                {
                    case ModCategory.Character:
                        categoryViewItem.Icon = new FontIcon() { Glyph = "\uE716" };

                        ViewModel.NavigationViewService.MenuItems!.Insert(index, categoryViewItem);
                        break;
                    case ModCategory.NPC:
                        categoryViewItem.Icon = new BitmapIcon()
                        {
                            UriSource = new Uri($"{App.ASSET_DIR}/NPC_Icon.png"),
                            ShowAsMonochrome = true
                        };

                        ViewModel.NavigationViewService.MenuItems!.Insert(index, categoryViewItem);
                        break;
                    case ModCategory.Object when category.InternalName.Id.Equals("OpenWorld", StringComparison.OrdinalIgnoreCase):
                        // 二开：合并后的「大世界」用地球图标，物件/武器两张卡片都在这个列表里
                        categoryViewItem.Icon = new FontIcon() { Glyph = "\uE774" };

                        ViewModel.NavigationViewService.MenuItems!.Insert(index, categoryViewItem);
                        break;
                    case ModCategory.Object:
                        categoryViewItem.Icon = new FontIcon() { Glyph = "\uE8FC" };

                        ViewModel.NavigationViewService.MenuItems!.Insert(index, categoryViewItem);
                        break;
                    case ModCategory.Weapons:
                        categoryViewItem.Icon = new BitmapIcon()
                        {
                            UriSource = new Uri($"{App.ASSET_DIR}/Weapon_Icon.png"),
                            ShowAsMonochrome = false
                        };

                        ViewModel.NavigationViewService.MenuItems!.Insert(index, categoryViewItem);
                        break;


                    case ModCategory.Ui:
                    case ModCategory.Gliders:
                    case ModCategory.Custom:
                    default:
                        categoryViewItem.Icon = new FontIcon() { Glyph = "\uF142" };
                        ViewModel.NavigationViewService.MenuItems!.Insert(index, categoryViewItem);
                        break;
                }

                index++;

                //const string menuName = "Categories";
                //if (NavigationViewControl.MenuItems[1] is NavigationViewItem { Tag: not null } menuItem &&
                //    menuItem.Tag.Equals(menuName))
                //{
                //    menuItem.MenuItems.Add(categoryViewItem);
                //}
                //else
                //{
                //    var categoriesItem = new NavigationViewItem()
                //    {
                //        Content = menuName,
                //        Icon = new FontIcon() { Glyph = "\uE712" },
                //        Tag = menuName,
                //        SelectsOnInvoked = false
                //    };


                //    categoriesItem.MenuItems.Add(categoryViewItem);

                //    NavigationHelper.SetNavigateToParameter(categoryViewItem, category);
                //    NavigationViewControl.MenuItems.Insert(1, categoriesItem);
                //    categoriesItem.IsExpanded = true;
                //}
            }
        });

        App.MainWindow.DispatcherQueue.EnqueueAsync(async () =>
        {
            var notSelectedGame = await ViewModel.SelectedGameService.GetNotSelectedGameAsync();

            foreach (var game in notSelectedGame.Reverse())
            {
                var content = new StackPanel()
                {
                    Orientation = Orientation.Horizontal
                };

                var gameInfo = await GameService.GetGameInfoAsync(game);

                if (gameInfo is null)
                    return;

                content.Children.Add(new Grid()
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(8),
                    Children =
                {
                    new Image()
                    {
                        Source = new BitmapImage(new Uri(gameInfo.GameIcon)) { DecodePixelWidth = 20 }
                    }
                }
                });

                content.Children.Add(new TextBlock()
                {
                    Text = gameInfo.GameName,
                    Margin = new Thickness(16, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });

                var navigationItem = new NavigationViewItem()
                {
                    Name = "SwitchGameButton",
                    Content = content,
                    Tag = $"{gameInfo.GameShortName}"
                };

                NavigationViewControl.FooterMenuItems.Insert(0, navigationItem);
                navigationItem.DoubleTapped += SwitchGameButtonOnDoubleTapped;

                var toolTip = new ToolTip
                {
                    Content = $"Double click to switch to {gameInfo.GameName}"
                };

                ToolTipService.SetToolTip(navigationItem, toolTip);
            }
        });
    }

    private void GlobalMouseHandler_Invoked(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled)
            return;

        // Check if mouse 4 or 5 is clicked
        var mouseButton = e.GetCurrentPoint(this).Properties.PointerUpdateKind;

        if (mouseButton is not (PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)) return;

        var navigationService = App.GetService<INavigationService>();

        switch (mouseButton)
        {
            case PointerUpdateKind.XButton1Pressed when navigationService.CanGoBack:
                navigationService.GoBack();
                break;
            case PointerUpdateKind.XButton2Pressed when navigationService.CanGoForward:
                navigationService.GoForward();
                break;
        }
    }


    private Storyboard? _flowStoryboard;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        TitleBarHelper.UpdateTitleBar(RequestedTheme);

        KeyboardAccelerators.Add(BuildKeyboardAccelerator(VirtualKey.Left, VirtualKeyModifiers.Menu));
        KeyboardAccelerators.Add(BuildKeyboardAccelerator(VirtualKey.GoBack));

        if (ThemeStyleService.Instance is not null)
            ThemeStyleService.Instance.Changed += OnThemeStyleChanged;

        ApplyFlowMotion();

        // 二开：切页面时新页面淡入放大（参考稿 panel.active 的 0.38s 过渡）
        NavigationFrame.Navigated += OnFrameNavigated;

        // 二开：点按音效 + 粒子挂在根上，全界面统一收 PointerPressed
        MotionFx.AttachClickFx(this, FxLayer);

        // 二开：背景樱花飘落，铺在最底层，跟界面风格同一套开关
        MotionFx.AttachSakura(ShellRoot);

        // 二开：看板娘跟着鼠标跑（默认趴着 / 按下张嘴）
        MotionFx.AttachCompanion(this, FxLayer);

        // 二开：侧边栏选中项的滑动指示条
        MotionFx.AttachNavIndicator(NavigationViewControl, FxLayer);

        await SyncDlss5ToggleAsync();
    }

    /// <summary>换风格时立刻启停流动光斑</summary>
    private void OnThemeStyleChanged(object? sender, OmniXThemeStyle style) => ApplyFlowMotion();

    /// <summary>
    ///     二开：切到新页面时补扫一遍手感、响一声，再把新页面滑进来。
    ///     动画本身在 Helpers/Xaml/PageTransitionFx.cs 里。
    /// </summary>
    private void OnFrameNavigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (sender is not Frame frame)
            return;

        // 新页面是新的一批元素，LayoutUpdated 不一定会再触发，这里补扫一次，
        // 否则切到别的页面后那些按钮就没有悬停反馈。
        MotionFx.ScanTree(frame);

        // 切页面一声"咚"。点导航项的"嗒"是先响的，两个音错开一点，听上去是连贯的两下
        UiSoundService.Instance?.PlayPopup();

        PageTransitionFx.Play(frame);
    }

    private void ApplyFlowMotion()
    {
        var enabled = ThemeStyleService.Instance?.MotionEnabled ?? false;

        _flowStoryboard?.Stop();
        _flowStoryboard = null;

        if (!enabled)
            return;

        var storyboard = new Storyboard();

        // 两个光斑走不同周期，看起来才不像在原地晃
        storyboard.Children.Add(Drift(FlowWarmMove, "X", 120, 22));
        storyboard.Children.Add(Drift(FlowWarmMove, "Y", -70, 19));
        storyboard.Children.Add(Drift(FlowCoolMove, "X", -100, 25));
        storyboard.Children.Add(Drift(FlowCoolMove, "Y", 80, 17));

        storyboard.Begin();
        _flowStoryboard = storyboard;
    }

    private static DoubleAnimation Drift(TranslateTransform transform, string property, double to, int seconds)
    {
        var animation = new DoubleAnimation
        {
            To = to,
            Duration = new Duration(TimeSpan.FromSeconds(seconds)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };

        Storyboard.SetTarget(animation, transform);
        Storyboard.SetTargetProperty(animation, property);

        return animation;
    }

    private bool _dlss5Syncing;

    /// <summary>
    ///     二开：把插件真实状态同步到开关上（不触发业务逻辑）。
    /// </summary>
    private async Task SyncDlss5ToggleAsync()
    {
        await ViewModel.RefreshDlss5Async();

        _dlss5Syncing = true;
        ModToggle.IsOn = ViewModel.ModEnabled;
        Dlss5Toggle.IsOn = ViewModel.Dlss5Enabled;
        _dlss5Syncing = false;
    }

    private async void ModToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        if (_dlss5Syncing || sender is not ToggleSwitch toggle)
            return;

        await ViewModel.SetModEnabledAsync(toggle.IsOn);

        _dlss5Syncing = true;
        toggle.IsOn = ViewModel.ModEnabled;
        _dlss5Syncing = false;
    }

    private async void Dlss5Toggle_OnToggled(object sender, RoutedEventArgs e)
    {
        if (_dlss5Syncing || sender is not ToggleSwitch toggle)
            return;

        await ViewModel.SetDlss5EnabledAsync(toggle.IsOn);

        _dlss5Syncing = true;
        toggle.IsOn = ViewModel.Dlss5Enabled;
        ModToggle.IsOn = ViewModel.ModEnabled;
        _dlss5Syncing = false;
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        var resource = args.WindowActivationState == WindowActivationState.Deactivated
            ? "WindowCaptionForegroundDisabled"
            : "WindowCaptionForeground";

        AppTitleBarText.Foreground = (SolidColorBrush)Application.Current.Resources[resource];
        App.AppTitlebar = AppTitleBarText as UIElement;

        if (args.WindowActivationState != WindowActivationState.Deactivated)
            RefreshStoreNavGate();
    }

    /// <summary>
    ///     二开：GameBanana 商城的「密钥激活」壳。
    ///     没激活：这一项就是普通「Mod 安装」，点进去是装 Mod 的引导页（跟别的
    ///     Mod 管理器没区别）；激活后：文案换成 GameBanana、图标换成商店、导航
    ///     目标换成在线商城。只换这一层皮，商城本体代码一行没动。
    /// </summary>
    /// <summary>上次刷新的激活状态，用来判定「密钥刚被点过」。</summary>
    private bool? _lastStoreUnlocked;

    private void RefreshStoreNavGate()
    {
        if (StoreNavItem is null)
            return;

        var unlocked = StoreKeyService.IsUnlocked;
        if (_lastStoreUnlocked is null || _lastStoreUnlocked != unlocked)
            Serilog.Log.Information("商城密钥壳 状态={State}", unlocked ? "已解锁" : "未激活(Mod 安装)");
        var changed = _lastStoreUnlocked is not null && _lastStoreUnlocked != unlocked;
        _lastStoreUnlocked = unlocked;

        // 密钥刚被点过：如果当前正停在功能专区，顺手重建卡片，
        // 让 GameBanana 卡当场出现/消失，不用切页面再回来
        if (changed && NavigationFrame.Content is FeatureAreaPage featureArea)
            featureArea.ViewModel.RefreshForStoreKey();

        var label = unlocked
            ? App.GetService<ILanguageLocalizer>()
                .GetLocalizedStringOrDefault("/ShellUi/Shell_NavGameBanana", "GameBanana")
            : App.GetService<ILanguageLocalizer>()
                .GetLocalizedStringOrDefault("/ShellUi/Shell_NavModInstall", "Mod 安装");

        if (!Equals(StoreNavItem.Content, label))
        {
            StoreNavItem.Content = label;
            AutomationProperties.SetName(StoreNavItem, label);
        }

        var glyph = unlocked ? "\uE719" : "\uE896";
        if (StoreNavIcon is not null && StoreNavIcon.Glyph != glyph)
            StoreNavIcon.Glyph = glyph;

        var target = unlocked
            ? "OMniX.WinUI.ViewModels.GameBananaStoreVM"
            : "OMniX.WinUI.ViewModels.ModInstallerVM";
        if (NavigationHelper.GetNavigateTo(StoreNavItem) != target)
            NavigationHelper.SetNavigateTo(StoreNavItem, target);
    }

    private void NavigationViewControl_DisplayModeChanged(NavigationView sender,
        NavigationViewDisplayModeChangedEventArgs args) =>
        UpdateTitleBarMargin();

    /// <summary>
    ///     标题栏左侧留出侧栏宽度，侧栏隐藏时铺满整个窗口
    /// </summary>
    private void UpdateTitleBarMargin()
    {
        AppTitleBar.Margin = new Thickness
        {
            Left = ViewModel.IsNotFirstTimeStartupPage ? 216 : 0,
            Top = AppTitleBar.Margin.Top,
            Right = AppTitleBar.Margin.Right,
            Bottom = AppTitleBar.Margin.Bottom
        };
    }

    private async void TutorialButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/aiertana/OMnix#readme"));
        }
        catch (Exception)
        {
            // ignored
        }
    }

    // 「关于」现在是独立页面（Views/AboutPage.xaml），不再是弹窗，这里就不用处理方法了。

    private static KeyboardAccelerator BuildKeyboardAccelerator(VirtualKey key, VirtualKeyModifiers? modifiers = null)
    {
        var keyboardAccelerator = new KeyboardAccelerator() { Key = key };

        if (modifiers.HasValue) keyboardAccelerator.Modifiers = modifiers.Value;

        keyboardAccelerator.Invoked += OnKeyboardAcceleratorInvoked;

        return keyboardAccelerator;
    }

    private static void OnKeyboardAcceleratorInvoked(KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        var navigationService = App.GetService<INavigationService>();

        var result = navigationService.GoBack();

        args.Handled = result;
    }

    private readonly VirtualKey[] _code = new[]
    {
        VirtualKey.Up, VirtualKey.Up, VirtualKey.Down, VirtualKey.Down, VirtualKey.Left, VirtualKey.Right,
        VirtualKey.Left, VirtualKey.Right, VirtualKey.B, VirtualKey.A, VirtualKey.Enter, VirtualKey.Space
    };

    private readonly List<VirtualKey> _codeKeys = new();

    private void GlobalKeyHandler_Invoked(object sender, KeyRoutedEventArgs e)
    {
        if (!IsEnabled)
            return;



        if (_code.Contains(e.Key))
        {
            //_codeKeys.AddRange(_code[..^2].Append(VirtualKey.Space));
            _codeKeys.Add(e.Key);
        }
        else
            _codeKeys.Clear();


        if (_codeKeys.Count == _code.Length - 1 &&
            _codeKeys.SequenceEqual(_code.Take(_code.Length - 2).Append(VirtualKey.Space)) ||
            _codeKeys.SequenceEqual(_code.Take(_code.Length - 2).Append(VirtualKey.Enter)))
        {
            Perform_XD();
            _codeKeys.Clear();
        }
        else if (_code.Length < _codeKeys.Count - 1)
            _codeKeys.Clear();
    }

    private void Perform_XD()
    {
        App.GetService<INavigationService>().NavigateTo(typeof(EasterEggVM).FullName!);
    }

    private async void SwitchGameButtonOnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not NavigationViewItem)
            return;
        e.Handled = true;
        await Task.Delay(200);

        if (sender is FrameworkElement { Tag: string gameName })
        {
            await App.GetService<LifeCycleService>()
                .RestartAsync(notifyOnError: true,
                    postShutdownLogic: () => ViewModel.SelectedGameService.SetSelectedGame(gameName))
                    .ConfigureAwait(false);
        }
    }
}