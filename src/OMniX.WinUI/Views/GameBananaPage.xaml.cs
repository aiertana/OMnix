using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OMniX.WinUI.ViewModels;
using Windows.System;

namespace OMniX.WinUI.Views;

/// <summary>
///     GameBanana 页（主窗口侧栏「GameBanana」）：浏览 / 搜索在线 Mod，点卡片打开下载安装页。
///     二开：由功能专区的独立弹窗融进主窗口 —— 不再弹窗，插件未装时先显示下载引导。
///     VM 是单例，回到页面列表还在；打开秒显上次缓存，再后台刷新。
/// </summary>
public sealed partial class GameBananaPage : Page
{
    public GameBananaStoreVM ViewModel { get; }

    public GameBananaPage()
    {
        // 二开：VM 注册成单例，跨导航保留列表状态（配合磁盘缓存秒显）
        ViewModel = App.GetService<GameBananaStoreVM>();

        // 二开：VM 里拿不到 XamlRoot，需要弹窗的失败由页面代弹（OpenMod 静默失败修复）
        ViewModel.RequestUserAlert += async message =>
        {
            if (XamlRoot is null)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                Title = "GameBanana 商店",
                Content = message,
                CloseButtonText = "知道了",
                XamlRoot = XamlRoot
            };
            await dialog.ShowAsync();
        };

        InitializeComponent();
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
        if (sender is ListView list)
        {
            var scrollViewer = FindScrollViewer(list);
            if (scrollViewer is not null)
            {
                var delta = e.GetCurrentPoint(list).Properties.MouseWheelDelta;
                scrollViewer.ChangeView(scrollViewer.HorizontalOffset - delta, null, null, true);
                e.Handled = true;
            }
        }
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
