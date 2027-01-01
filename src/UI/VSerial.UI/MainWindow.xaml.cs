using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using VSerial.UI.ViewModels;
using VSerial.UI.Views;
using Wpf.Ui.Controls;

namespace VSerial.UI;

/// <summary>
/// Fluent Design 主窗口后台代码，继承自 WPF-UI 的 FluentWindow，并提供平滑的页面切换动画
/// </summary>
public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _monitorTimer;

    public MainWindow()
    {
        InitializeComponent();

        _viewModel = (MainViewModel)DataContext;

        // 挂接操作确认对话框
        _viewModel.ConfirmFunc = (message, title) =>
        {
            return ModernDialog.ShowConfirm(this, message, title);
        };

        // 挂接错误与提示信息对话框
        _viewModel.AlertFunc = (message, title) =>
        {
            var lower = title.ToLowerInvariant();
            var type = lower.Contains("失败") || lower.Contains("错误") || lower.Contains("异常") || lower.Contains("error") || lower.Contains("fail")
                ? ModernDialogType.Error
                : (lower.Contains("成功") || lower.Contains("success") ? ModernDialogType.Success : ModernDialogType.Information);

            ModernDialog.ShowAlert(this, message, title, type);
        };

        // 挂接新建虚拟串口通道向导窗口（支持 Pair / Loopback / Split / Join / Bundle 及物理串口接入）
        _viewModel.ShowCreateChannelDialogFunc = () =>
        {
            var dialog = new CreatePairDialog
            {
                Owner = this
            };

            bool? result = dialog.ShowDialog();
            if (result == true && dialog.ChannelResult != null)
            {
                return Task.FromResult(dialog.ChannelResult);
            }

            return Task.FromResult<(int channelId, VSerial.Core.Models.ChannelType channelType, System.Collections.Generic.IReadOnlyList<string> sourcePorts, System.Collections.Generic.IReadOnlyList<string> targetPorts, bool emulateBaudRate, System.Collections.Generic.IReadOnlyList<string>? physicalPorts)?>(null);
        };

        // 保留旧版配对弹窗委托兼容
        _viewModel.ShowCreateDialogFunc = () =>
        {
            var dialog = new CreatePairDialog
            {
                Owner = this
            };

            bool? result = dialog.ShowDialog();
            if (result == true && dialog.Result != null)
            {
                return Task.FromResult<(int pairId, string portA, string portB, bool emulateBaudRate)?>(dialog.Result);
            }

            return Task.FromResult<(int pairId, string portA, string portB, bool emulateBaudRate)?>(null);
        };

        // 挂接导出/导入配置方案的文件对话框
        _viewModel.ShowSaveFileDialogFunc = () =>
        {
            var dlg = new SaveFileDialog
            {
                Filter = "JSON Profile (*.json)|*.json|All Files (*.*)|*.*",
                FileName = "vserial-profile.json"
            };
            return dlg.ShowDialog(this) == true ? dlg.FileName : null;
        };

        _viewModel.ShowOpenFileDialogFunc = () =>
        {
            var dlg = new OpenFileDialog
            {
                Filter = "JSON Profile (*.json)|*.json|All Files (*.*)|*.*"
            };
            return dlg.ShowDialog(this) == true ? dlg.FileName : null;
        };

        // 页面切换入场动画（Opacity + Y 位移微交互）与横向 NavigationView 选中态同步
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentPage))
            {
                SyncNavigationSelection(_viewModel.CurrentPage);
                FrameworkElement? target = _viewModel.CurrentPage switch
                {
                    "Driver" => DriverPageView,
                    "Settings" => SettingsPageView,
                    _ => PortsPageView
                };
                if (target != null)
                {
                    AnimatePageEnter(target);
                }
            }
        };

        SyncNavigationSelection(_viewModel.CurrentPage);

        // 实时监控定时轮询（仅在串口管理页且选中通道时拉取）
        _monitorTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(_viewModel.PollIntervalMs)
        };
        _monitorTimer.Tick += async (_, _) =>
        {
            if (!_viewModel.IsBusy && _viewModel.IsPortsPage && _viewModel.SelectedPair != null)
            {
                await _viewModel.PollSelectedPairMetricsAsync();
            }
        };

        // 响应设置页中监控轮询频率变化
        _viewModel.PollIntervalChanged += ms =>
        {
            _monitorTimer.Interval = TimeSpan.FromMilliseconds(ms);
        };

        Closed += async (_, _) =>
        {
            _monitorTimer.Stop();
            await _viewModel.StopAllBridgesAsync();
        };

        Loaded += async (_, _) =>
        {
            AnimatePageEnter(PortsPageView);
            await _viewModel.RefreshAsync();
            _monitorTimer.Start();
        };
    }

    /// <summary>
    /// 同步横向 NavigationView 导航项的激活状态指示条
    /// </summary>
    private void SyncNavigationSelection(string pageName)
    {
        NavItemPorts.IsActive = string.Equals(pageName, "Ports", StringComparison.OrdinalIgnoreCase);
        NavItemDriver.IsActive = string.Equals(pageName, "Driver", StringComparison.OrdinalIgnoreCase);
        NavItemSettings.IsActive = string.Equals(pageName, "Settings", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 处理横向 NavigationView 键盘或点击触发的页面切换兜底
    /// </summary>
    private void RootNavigation_ItemInvoked(NavigationView sender, RoutedEventArgs args)
    {
        if (sender.SelectedItem is NavigationViewItem item && item.Tag is string tag && !string.IsNullOrWhiteSpace(tag))
        {
            _viewModel.CurrentPage = tag;
        }
    }

    /// <summary>
    /// 执行 220ms Fluent 风格页面平滑入场动画
    /// </summary>
    private static void AnimatePageEnter(FrameworkElement view)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(220);

        view.Opacity = 0;
        var opacityAnim = new DoubleAnimation(0, 1, duration) { EasingFunction = ease };
        view.BeginAnimation(OpacityProperty, opacityAnim);

        if (view.RenderTransform is TranslateTransform transform)
        {
            transform.Y = 16;
            var moveAnim = new DoubleAnimation(16, 0, duration) { EasingFunction = ease };
            transform.BeginAnimation(TranslateTransform.YProperty, moveAnim);
        }
    }
}
