using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OMniX.Core.GamesService.Interfaces;
using OMniX.WinUI.ViewModels;
using OMniX.WinUI.ViewModels.ModPageViewModels;
using Windows.System;

namespace OMniX.WinUI.Views;

/// <summary>
///     GameBanana 页（主窗口侧栏「GameBanana」）：浏览 / 搜索在线 Mod，点卡片打开下载安装页。
///     二开：由功能专区的独立弹窗融进主窗口 —— 不再弹窗，插件未装时先显示下载引导。
///     VM 是单例，回到页面列表还在；打开秒显上次缓存，再后台刷新。
///     二开：Mod 详情改为页内 overlay（Timbre 式页面内导航），不再弹独立窗口。
/// </summary>
public sealed partial class GameBananaPage : Page
{
    public GameBananaStoreVM ViewModel { get; }

    private CancellationTokenSource? _detailCts;

    public GameBananaPage()
    {
        // 二开：VM 注册成单例，跨导航保留列表状态（配合磁盘缓存秒显）
        ViewModel = App.GetService<GameBananaStoreVM>();

        // 二开：VM 是单例、页面是 transient —— 每次导航都会 new 一个 Page。
        // 以前只 += 不 -=，来回切几次后同一个事件会挂好几份处理器：
        // 点一次卡片弹好几个 ContentDialog（第二个 ShowAsync 直接抛异常），
        // 整个页面看起来就「卡死不刷新」。订阅前解绑、Unloaded 再解绑一次。
        ViewModel.RequestUserAlert -= OnRequestUserAlert;
        ViewModel.RequestUserAlert += OnRequestUserAlert;
        ViewModel.DetailRequested -= OnDetailRequested;
        ViewModel.DetailRequested += OnDetailRequested;
        Unloaded += (_, _) =>
        {
            ViewModel.RequestUserAlert -= OnRequestUserAlert;
            ViewModel.DetailRequested -= OnDetailRequested;
        };

        InitializeComponent();
    }

    private bool _alertOpen;

    /// <summary>VM 里拿不到 XamlRoot，需要弹窗的失败由页面代弹；同一时刻只允许一个。</summary>
    private async void OnRequestUserAlert(string message)
    {
        if (XamlRoot is null || _alertOpen)
        {
            return;
        }

        _alertOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = "GameBanana 商店",
                Content = message,
                CloseButtonText = "知道了",
                XamlRoot = XamlRoot
            };
            await dialog.ShowAsync();
        }
        finally
        {
            _alertOpen = false;
        }
    }

    /// <summary>结果态排序 tabs：Tag 是排序下标，切一次就重新拉一批（Timbre 式 route 切换）。</summary>
    private void SortTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, out var index))
        {
            ViewModel.ChangeSort(index);
        }
    }

    private bool _initialized;

    /// <summary>进入页面即恢复：引导态只查插件状态；商店态秒显缓存后后台刷新。</summary>
    private async void PageRoot_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await ViewModel.InitializeAsync();
    }

    /// <summary>
    ///     二开：banner 按窗口宽度等比缩放。以前写死 280 高，窗口一窄光 banner
    ///     就吃掉大半屏，下面四个分区全被挤出可视区。参考稿比例 1200×280。
    /// </summary>
    private void PageRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (BannerFlip is null || e.NewSize.Width <= 0)
        {
            return;
        }

        // banner 外层 Grid 限宽 1500 且左右各留 14，按它实际能拿到的宽度算
        var bannerWidth = Math.Min(e.NewSize.Width - 28, 1500);
        var height = Math.Clamp(bannerWidth * 280.0 / 1200.0, 140, 280);

        // 避免布局回环：高度没明显变化就不写回
        if (Math.Abs(BannerFlip.Height - height) > 0.5)
        {
            BannerFlip.Height = height;
        }
    }

    /// <summary>
    ///     二开：四个横向卡片行的 ListView 内部 ScrollViewer 会把竖直滚轮转成横滚
    ///     并标记 Handled，页面级 HomeScroll 就收不到，鼠标停在卡片上时商店滚不动。
    ///     用 handledEventsToo 拿到已被处理的事件，统一转发成页面竖直滚动。
    /// </summary>
    private void CardRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement row || row.Tag is true)
        {
            return;
        }

        row.Tag = true;
        row.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(CardRow_PointerWheelChanged),
            handledEventsToo: true);
    }

    private void CardRow_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (HomeScroll is null)
        {
            return;
        }

        // Shift + 滚轮仍保留卡片行的横向浏览
        if ((e.KeyModifiers & VirtualKeyModifiers.Shift) == VirtualKeyModifiers.Shift)
        {
            return;
        }

        var delta = e.GetCurrentPoint(HomeScroll).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        HomeScroll.ChangeView(null, HomeScroll.VerticalOffset - delta, null, true);
        e.Handled = true;
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            ViewModel.SearchCommand.Execute(null);
        }
    }

    private void ResultCard_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is StoreModCardVm card)
        {
            ViewModel.OpenModCommand.Execute(card);
        }
    }

    /// <summary>banner 里的「查看详情 / 下载」按钮（DataTemplate 内不能 x:Bind 页面根，走事件）。</summary>
    private void BannerMod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: StoreModCardVm card })
        {
            ViewModel.OpenModCommand.Execute(card);
        }
    }

    private void RootCategoryList_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CategoryOptionVm item)
        {
            ViewModel.SelectPillItem(item);
        }
    }

    /// <summary>筛选条「← 返回全部」：回首页分区态。</summary>
    private void BackToAll_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.PillItems.Count > 0)
        {
            ViewModel.SelectPillItem(ViewModel.PillItems[0]);
        }
    }

    /// <summary>点卡片 → 页内 overlay 打开详情视图；target 可空，详情页自带安装目标选择器。</summary>
    private void OnDetailRequested(Uri url, IModdableObject? target)
    {
        CloseDetailView();

        _detailCts = new CancellationTokenSource();
        var viewModel = new ModPageVM(url, target, null, _detailCts.Token);
        var detail = new GbModDetailView(viewModel);
        detail.CloseRequested += CloseDetailView;
        DetailHost.Content = detail;
        DetailOverlay.Visibility = Visibility.Visible;
    }

    /// <summary>收起详情 overlay 并取消其加载/下载令牌。</summary>
    private void CloseDetailView()
    {
        if (_detailCts is not null)
        {
            var cts = _detailCts;
            _detailCts = null;
            cts.Cancel();
            cts.Dispose();
        }

        DetailHost.Content = null;
        DetailOverlay.Visibility = Visibility.Collapsed;
    }

    /// <summary>打开角色面板（顶部「角色 ▾」）：先确保数据就绪，再对齐按钮下方弹出。
    /// 面板右缘与按钮右缘对齐（按钮贴内容区右缘，按左缘对齐会溢出被裁），窄窗再往左收。</summary>
    private async void SubCategoryPicker_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnsureCharacterPickerCommand.ExecuteAsync(null);

        var transform = CharacterPickerButton.TransformToVisual(Content);
        var pos = transform.TransformPoint(new Windows.Foundation.Point(0, 0));

        const double panelWidth = 260;
        var rightAligned = pos.X + CharacterPickerButton.ActualWidth - panelWidth;
        SubCategoryPopup.HorizontalOffset = Math.Clamp(rightAligned, 4, Math.Max(4, pos.X));
        SubCategoryPopup.VerticalOffset = pos.Y + CharacterPickerButton.ActualHeight + 4;
        SubCategoryPopup.IsOpen = true;
    }

    private void SubCategoryList_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CategoryOptionVm sub)
        {
            ViewModel.SelectCharacterFromPicker(sub);
            SubCategoryPopup.IsOpen = false;
        }
    }

    private void DownloadPlugin_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.DownloadPluginCommand.Execute(null);
    }

    /// <summary>pill 行滚轮横滚：竖直滚轮转成横向偏移，角色多时滚一滚就能看到后面的。</summary>
    private void PillList_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is ScrollViewer scrollViewer)
        {
            var delta = e.GetCurrentPoint(scrollViewer).Properties.MouseWheelDelta;
            scrollViewer.ChangeView(scrollViewer.HorizontalOffset - delta, null, null, true);
            e.Handled = true;
        }
    }

    /// <summary>
    ///     pill 点击（ItemsControl 方案，不再经过 ListView.ItemClick）：
    ///     DataContext 就是分类项，直接交给 VM。区分「全选/取消」语义由 VM 处理。
    /// </summary>
    private void PillRadio_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CategoryOptionVm item)
        {
            ViewModel.SelectPillItem(item);
        }
    }

    /// <summary>
    ///     banner 的 FlipView 自带左右切换箭头，两侧会露出竖条底色，与透明融合的
    ///     banner 不搭 —— 直接藏掉（自动轮换 5 秒一换，不需要手动箭头）。
    /// </summary>
    private void BannerFlip_Loaded(object sender, RoutedEventArgs e)
    {
        HideFlipViewNavButtons(BannerFlip);
        BannerFlip.SizeChanged += (_, _) => HideFlipViewNavButtons(BannerFlip);
    }

    private void HideFlipViewNavButtons(object flipViewElement)
    {
        foreach (var name in new[] { "PreviousButton", "NextButton" })
        {
            var target = FindChildByName(flipViewElement as FrameworkElement, name);
            if (target is not null)
            {
                target.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>按名字在可视树里递归找子元素（模板内的按钮不在常规 FindName 范围）。</summary>
    private static FrameworkElement? FindChildByName(FrameworkElement? parent, string name)
    {
        if (parent is null)
        {
            return null;
        }

        if (parent.FindName(name) is FrameworkElement direct)
        {
            return direct;
        }

        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i) is FrameworkElement child)
            {
                if (child.Name == name)
                {
                    return child;
                }

                var nested = FindChildByName(child, name);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var children = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < children; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            var found = FindScrollViewer(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>代理设置对话框：跟随系统 / 手动填地址 / 关闭。与原弹窗一致，改完重搜生效。</summary>
    private async void ProxySettings_Click(object sender, RoutedEventArgs e)
    {
        var modeCombo = new ComboBox { Width = 280, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var (mode, label) in new[]
                 {
                     (OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.None, "不使用代理"),
                     (OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.System, "跟随系统代理"),
                     (OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.Manual, "手动指定地址")
                 })
        {
            modeCombo.Items.Add(new ComboBoxItem { Content = label, Tag = mode });
            if (OMniX.Core.Services.GameBanana.GameBananaProxy.Mode == mode)
            {
                modeCombo.SelectedIndex = modeCombo.Items.Count - 1;
            }
        }

        var manualBox = new TextBox
        {
            Width = 280,
            PlaceholderText = "http://127.0.0.1:7890",
            Text = OMniX.Core.Services.GameBanana.GameBananaProxy.ManualUrl,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        manualBox.Header = "手动代理地址（本地加速端口）";

        var tip = new TextBlock
        {
            Text = "上不去 GameBanana 时：开着加速软件的话选「跟随系统代理」，" +
                   "或者手动填本地端口（如 Clash 的 7890）。改完点「搜索」或重新进入本页生效。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Microsoft.UI.Colors.Gray),
            Margin = new Thickness(0, 8, 0, 0)
        };

        var stack = new StackPanel { Spacing = 12 };
        var modeLabel = new TextBlock { Text = "代理模式" };
        stack.Children.Add(modeLabel);
        stack.Children.Add(modeCombo);
        stack.Children.Add(manualBox);

        // 测试连接：按弹窗当前的选择（还没保存也能测）临时开一条通道试 GameBanana
        var testRow = new StackPanel { Spacing = 4 };
        var testButton = new Button { Content = "测试连接", HorizontalAlignment = HorizontalAlignment.Left };
        var testResult = new TextBlock { TextWrapping = TextWrapping.Wrap };
        testRow.Children.Add(testButton);
        testRow.Children.Add(testResult);
        stack.Children.Add(testRow);
        stack.Children.Add(tip);

        testButton.Click += async (s, e) =>
        {
            testButton.IsEnabled = false;
            testResult.Text = "测试中…";

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var mode = ((ComboBoxItem)modeCombo.SelectedItem!)?.Tag is OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode m
                    ? m
                    : OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.None;
                var proxyUri = mode switch
                {
                    OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.System =>
                        OMniX.Core.Services.GameBanana.GameBananaProxy.GetSystemProxyUri(),
                    OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.Manual
                        when Uri.TryCreate(manualBox.Text.Trim(), UriKind.Absolute, out var u)
                        && u.Scheme is "http" or "https" => u,
                    _ => null
                };

                using var handler = new HttpClientHandler();
                if (proxyUri is not null)
                {
                    handler.UseProxy = true;
                    handler.Proxy = new System.Net.WebProxy(proxyUri);
                }

                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
                using var response = await client.GetAsync("https://gamebanana.com/apiv11").ConfigureAwait(true);
                response.EnsureSuccessStatusCode();
                testResult.Text = $"✓ 连接正常（{sw.ElapsedMilliseconds / 1000.0:F1} 秒，HTTP {(int)response.StatusCode}）";
            }
            catch (Exception ex)
            {
                testResult.Text = $"✗ 连不上：{ex.Message}\n检查加速器是否在跑、换节点，或改用手动代理地址";
            }

            testButton.IsEnabled = true;
        };

        var dialog = new ContentDialog
        {
            Title = "GameBanana 访问代理",
            Content = stack,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var selectedMode = ((ComboBoxItem)modeCombo.SelectedItem!)?.Tag is OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode m2
            ? m2
            : OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.None;
        OMniX.Core.Services.GameBanana.GameBananaProxy.Mode = selectedMode;
        OMniX.Core.Services.GameBanana.GameBananaProxy.ManualUrl = manualBox.Text.Trim();
        OMniX.Core.Services.GameBanana.GameBananaProxy.Save();

        ViewModel.StatusText =
            selectedMode == OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.None ? "代理已关闭，点「搜索」或重新进入本页生效"
            : selectedMode == OMniX.Core.Services.GameBanana.GameBananaProxy.ProxyMode.System ? "将跟随系统代理，点「搜索」或重新进入本页生效"
            : "将使用手动代理，点「搜索」或重新进入本页生效";
    }
}
