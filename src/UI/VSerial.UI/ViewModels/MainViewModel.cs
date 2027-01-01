using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Input;
using VSerial.Core.Exceptions;
using VSerial.Core.Models;
using VSerial.Core.Services;
using VSerial.Core.Services.BridgeIpc;
using VSerial.Interop;
using VSerial.UI.Common;
using VSerial.UI.Localization;
using Wpf.Ui.Appearance;

namespace VSerial.UI.ViewModels;

/// <summary>
/// 主界面视图模型，协调虚拟串口与驱动的核心业务操作并接入多语言本地化服务
/// </summary>
public class MainViewModel : ViewModelBase
{
    private readonly IVSerialService _vserialService;
    private readonly IDriverService _driverService;
    private readonly IPortMonitorService _monitorService;
    private readonly IHardwarePortBridgeService _bridgeService;

    private ObservableCollection<VirtualPortPair> _pairs = new();
    private ObservableCollection<PortMetricsSnapshot> _allPortMetrics = new();
    private ObservableCollection<PortMetricsSnapshot> _selectedPairMemberMetrics = new();
    private VirtualPortPair? _selectedPair;
    private PortMetricsSnapshot? _selectedPortAMetrics;
    private PortMetricsSnapshot? _selectedPortBMetrics;
    private DriverStatusInfo? _driverStatus;
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private double _busyProgress;
    private bool _isBusyProgressDeterminate;
    private string _busyDetailMessage = string.Empty;
    private string _statusText = string.Empty;
    private string _lastRefreshTime = string.Empty;
    private bool _isElevated;
    private string _currentPage = "Ports";
    private bool _isDarkTheme;
    private int _pollIntervalMs = 500;

    /// <summary>
    /// 监控轮询间隔变更事件（供主窗口动态更新 DispatcherTimer）
    /// </summary>
    public event Action<int>? PollIntervalChanged;

    /// <summary>
    /// 弹窗确认委托（可由视图注入或测试 Mock）
    /// </summary>
    public Func<string, string, bool>? ConfirmFunc { get; set; }

    /// <summary>
    /// 弹窗警告提示委托
    /// </summary>
    public Action<string, string>? AlertFunc { get; set; }

    /// <summary>
    /// 打开新建配对对话框委托 (返回 (pairId, portA, portB, emulateBaudRate) 或 null)
    /// </summary>
    public Func<Task<(int pairId, string portA, string portB, bool emulateBaudRate)?>>? ShowCreateDialogFunc { get; set; }

    /// <summary>
    /// 打开新建多拓扑通道对话框委托（支持 Pair / Loopback / Split / Join / Bundle 及多物理串口接入）
    /// </summary>
    public Func<Task<(int channelId, ChannelType channelType, IReadOnlyList<string> sourcePorts, IReadOnlyList<string> targetPorts, bool emulateBaudRate, IReadOnlyList<string>? physicalPorts)?>>? ShowCreateChannelDialogFunc { get; set; }

    /// <summary>
    /// 打开保存文件对话框委托（用于导出配置方案）
    /// </summary>
    public Func<string?>? ShowSaveFileDialogFunc { get; set; }

    /// <summary>
    /// 打开选择文件对话框委托（用于导入配置方案）
    /// </summary>
    public Func<string?>? ShowOpenFileDialogFunc { get; set; }

    // 属性绑定
    public ObservableCollection<VirtualPortPair> Pairs
    {
        get => _pairs;
        set
        {
            if (SetProperty(ref _pairs, value))
            {
                OnPropertyChanged(nameof(HasPairs));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    /// <summary>
    /// 是否存在已配置的虚拟串口对
    /// </summary>
    public bool HasPairs => Pairs.Count > 0;

    /// <summary>
    /// 当前是否无任何虚拟串口对
    /// </summary>
    public bool IsEmpty => Pairs.Count == 0;

    public VirtualPortPair? SelectedPair
    {
        get => _selectedPair;
        set
        {
            if (SetProperty(ref _selectedPair, value))
            {
                OnPropertyChanged(nameof(HasSelectedPair));
                OnPropertyChanged(nameof(IsSelectedPairDisabled));
                OnPropertyChanged(nameof(IsSelectedPairEmulateBaudEnabled));
                OnPropertyChanged(nameof(IsSelectedPairHasPhysicalPort));
                OnPropertyChanged(nameof(IsSelectedPairBridgeRunning));
                OnPropertyChanged(nameof(SelectedPairBridgeStatusText));
                OnPropertyChanged(nameof(ToggleEnableButtonText));
                OnPropertyChanged(nameof(ToggleBaudPaceButtonText));
                OnPropertyChanged(nameof(ToggleBridgeButtonText));
                OnPropertyChanged(nameof(SelectedPairSourcePorts));
                OnPropertyChanged(nameof(SelectedPairTargetPorts));
                OnPropertyChanged(nameof(HasSelectedPairTargetPorts));
                if (value == null)
                {
                    SelectedPortAMetrics = null;
                    SelectedPortBMetrics = null;
                    SelectedPairMemberMetrics = new ObservableCollection<PortMetricsSnapshot>();
                }
            }
        }
    }

    public bool HasSelectedPair => SelectedPair != null;

    /// <summary>
    /// 当前选中通道是否处于主动禁用状态
    /// </summary>
    public bool IsSelectedPairDisabled => SelectedPair?.Status == PairStatus.Disabled;

    /// <summary>
    /// 当前选中通道是否绑定了物理硬件串口
    /// </summary>
    public bool IsSelectedPairHasPhysicalPort => SelectedPair?.HasPhysicalPort == true;

    /// <summary>
    /// 当前选中通道的物理桥接守护是否正在运行
    /// </summary>
    public bool IsSelectedPairBridgeRunning =>
        SelectedPair != null && _bridgeService.IsBridgeRunning(SelectedPair.PairId);

    /// <summary>
    /// 当前选中通道的物理桥接状态显示文本
    /// </summary>
    public string SelectedPairBridgeStatusText => IsSelectedPairBridgeRunning
        ? LocalizationManager.GetString("Bridge_Running", "Bridge Running")
        : LocalizationManager.GetString("Bridge_Stopped", "Bridge Stopped");

    /// <summary>
    /// 启/禁用按钮本地化文本
    /// </summary>
    public string ToggleEnableButtonText => IsSelectedPairDisabled
        ? LocalizationManager.GetString("Btn_EnablePair", "Enable")
        : LocalizationManager.GetString("Btn_DisablePair", "Disable");

    /// <summary>
    /// 波特率限速按钮本地化文本
    /// </summary>
    public string ToggleBaudPaceButtonText => IsSelectedPairEmulateBaudEnabled
        ? LocalizationManager.GetString("Monitor_BaudPaceOn", "Baud Pacing: ON")
        : LocalizationManager.GetString("Monitor_BaudPaceOff", "Baud Pacing: OFF");

    /// <summary>
    /// 物理桥接启停按钮本地化文本
    /// </summary>
    public string ToggleBridgeButtonText => IsSelectedPairBridgeRunning
        ? LocalizationManager.GetString("Btn_StopBridge", "Stop Bridge")
        : LocalizationManager.GetString("Btn_StartBridge", "Start Bridge");

    /// <summary>
    /// 当前选中通道是否已开启严格波特率仿真限速
    /// </summary>
    public bool IsSelectedPairEmulateBaudEnabled =>
        SelectedPortAMetrics?.EmulateBaudRate ??
        SelectedPortBMetrics?.EmulateBaudRate ??
        SelectedPair?.PortA.EmulateBaudRate ??
        false;

    /// <summary>
    /// 选中通道的输入/源端成员端口集合（兼容 Pair / Loopback / Split / Join / Bundle）
    /// </summary>
    public IReadOnlyList<VirtualPortInfo> SelectedPairSourcePorts =>
        SelectedPair?.SourcePorts ?? Array.Empty<VirtualPortInfo>();

    /// <summary>
    /// 选中通道的输出/目标端成员端口集合（兼容 Pair / Split / Join）
    /// </summary>
    public IReadOnlyList<VirtualPortInfo> SelectedPairTargetPorts =>
        SelectedPair?.TargetPorts ?? Array.Empty<VirtualPortInfo>();

    /// <summary>
    /// 选中通道是否存在独立目标端集合（Loopback / Bundle 模式下为 false）
    /// </summary>
    public bool HasSelectedPairTargetPorts => SelectedPairTargetPorts.Count > 0;

    /// <summary>
    /// 选中通道的全部成员端口实时指标集合（动态适配任意端口数量）
    /// </summary>
    public ObservableCollection<PortMetricsSnapshot> SelectedPairMemberMetrics
    {
        get => _selectedPairMemberMetrics;
        set => SetProperty(ref _selectedPairMemberMetrics, value);
    }

    public PortMetricsSnapshot? SelectedPortAMetrics
    {
        get => _selectedPortAMetrics;
        set
        {
            if (SetProperty(ref _selectedPortAMetrics, value))
            {
                OnPropertyChanged(nameof(IsSelectedPairEmulateBaudEnabled));
                OnPropertyChanged(nameof(ToggleBaudPaceButtonText));
            }
        }
    }

    public PortMetricsSnapshot? SelectedPortBMetrics
    {
        get => _selectedPortBMetrics;
        set
        {
            if (SetProperty(ref _selectedPortBMetrics, value))
            {
                OnPropertyChanged(nameof(IsSelectedPairEmulateBaudEnabled));
                OnPropertyChanged(nameof(ToggleBaudPaceButtonText));
            }
        }
    }

    public ObservableCollection<PortMetricsSnapshot> AllPortMetrics
    {
        get => _allPortMetrics;
        set
        {
            if (SetProperty(ref _allPortMetrics, value))
            {
                OnPropertyChanged(nameof(HasMonitorPorts));
                OnPropertyChanged(nameof(IsMonitorEmpty));
            }
        }
    }

    public bool HasMonitorPorts => AllPortMetrics.Count > 0;
    public bool IsMonitorEmpty => AllPortMetrics.Count == 0;

    public string CurrentPage
    {
        get => _currentPage;
        set
        {
            if (SetProperty(ref _currentPage, value))
            {
                OnPropertyChanged(nameof(IsPortsPage));
                OnPropertyChanged(nameof(IsMonitorPage));
                OnPropertyChanged(nameof(IsDriverPage));
                OnPropertyChanged(nameof(IsSettingsPage));
            }
        }
    }

    public bool IsPortsPage => string.Equals(CurrentPage, "Ports", StringComparison.OrdinalIgnoreCase);
    public bool IsMonitorPage => string.Equals(CurrentPage, "Monitor", StringComparison.OrdinalIgnoreCase);
    public bool IsDriverPage => string.Equals(CurrentPage, "Driver", StringComparison.OrdinalIgnoreCase);
    public bool IsSettingsPage => string.Equals(CurrentPage, "Settings", StringComparison.OrdinalIgnoreCase);

    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        set
        {
            if (SetProperty(ref _isDarkTheme, value))
            {
                string themeName = value ? "Dark" : "Light";
                LocalizationManager.SaveThemePreference(themeName);
                try
                {
                    if (System.Windows.Application.Current != null)
                    {
                        ApplicationThemeManager.Apply(value ? ApplicationTheme.Dark : ApplicationTheme.Light);
                    }
                }
                catch
                {
                    // 单元测试等无 WPF Application 宿主机场景下忽略主题资源切换异常
                }
            }
        }
    }

    public IReadOnlyList<int> SupportedPollIntervals { get; } = new[] { 250, 500, 1000 };

    public int PollIntervalMs
    {
        get => _pollIntervalMs;
        set
        {
            if (value > 0 && SetProperty(ref _pollIntervalMs, value))
            {
                PollIntervalChanged?.Invoke(value);
            }
        }
    }

    public string AppVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.2.0";

    public ICommand NavigateCommand { get; }

    public DriverStatusInfo? DriverStatus
    {
        get => _driverStatus;
        set => SetProperty(ref _driverStatus, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public string BusyMessage
    {
        get => _busyMessage;
        set => SetProperty(ref _busyMessage, value);
    }

    /// <summary>
    /// 当前异步操作进度百分比（0~100）
    /// </summary>
    public double BusyProgress
    {
        get => _busyProgress;
        set
        {
            if (SetProperty(ref _busyProgress, value))
            {
                OnPropertyChanged(nameof(BusyProgressText));
            }
        }
    }

    /// <summary>
    /// 是否展示确定性进度条（false 时展示循环等待环）
    /// </summary>
    public bool IsBusyProgressDeterminate
    {
        get => _isBusyProgressDeterminate;
        set => SetProperty(ref _isBusyProgressDeterminate, value);
    }

    /// <summary>
    /// 当前异步操作的子步骤说明文字
    /// </summary>
    public string BusyDetailMessage
    {
        get => _busyDetailMessage;
        set => SetProperty(ref _busyDetailMessage, value);
    }

    /// <summary>
    /// 百分比文本（如 60%）
    /// </summary>
    public string BusyProgressText => $"{(int)Math.Round(BusyProgress)}%";

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public string LastRefreshTime
    {
        get => _lastRefreshTime;
        set => SetProperty(ref _lastRefreshTime, value);
    }

    public bool IsElevated
    {
        get => _isElevated;
        set => SetProperty(ref _isElevated, value);
    }

    // 多语言管理支持
    public IReadOnlyList<LanguageInfo> SupportedLanguages => LocalizationManager.SupportedLanguages;

    public LanguageInfo CurrentLanguage
    {
        get => SupportedLanguages.FirstOrDefault(l => string.Equals(l.Code, LocalizationManager.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase))
               ?? SupportedLanguages[0];
        set
        {
            if (value != null && !string.Equals(value.Code, LocalizationManager.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase))
            {
                LocalizationManager.ApplyLanguage(value.Code);
                OnPropertyChanged(nameof(CurrentLanguage));
            }
        }
    }

    public ICommand ChangeLanguageCommand { get; }

    // 命令绑定
    public ICommand RefreshCommand { get; }
    public ICommand CreatePairCommand { get; }
    public ICommand DeletePairCommand { get; }
    public ICommand DeleteAllPairsCommand { get; }
    public ICommand InstallDriverCommand { get; }
    public ICommand UninstallDriverCommand { get; }
    public ICommand RestartAsAdminCommand { get; }
    public ICommand TogglePairEnabledCommand { get; }
    public ICommand ExportProfileCommand { get; }
    public ICommand ImportProfileCommand { get; }
    public ICommand ToggleEmulateBaudCommand { get; }
    public ICommand ToggleBridgeCommand { get; }

    /// <summary>
    /// XAML 标记解析与默认运行无参构造函数
    /// </summary>
    public MainViewModel() : this(null, null, null, null)
    {
    }

    /// <summary>
    /// 支持依赖注入或单元测试模拟服务的构造函数
    /// </summary>
    public MainViewModel(
        IVSerialService? vserialService,
        IDriverService? driverService,
        IPortMonitorService? monitorService = null,
        IHardwarePortBridgeService? bridgeService = null)
    {
        _vserialService = vserialService ?? new VSerialService();
        _driverService = driverService ?? new DriverService(_vserialService);
        _monitorService = monitorService ?? new PortMonitorService();
        _bridgeService = bridgeService ?? new RemoteOrLocalBridgeService(_monitorService);
        _bridgeService.BridgeStateChanged += (channelId, _, _) =>
        {
            if (SelectedPair?.PairId == channelId)
            {
                OnPropertyChanged(nameof(IsSelectedPairBridgeRunning));
                OnPropertyChanged(nameof(SelectedPairBridgeStatusText));
                OnPropertyChanged(nameof(ToggleBridgeButtonText));
            }
        };

        _statusText = LocalizationManager.GetString("Status_Ready", "Ready");
        _lastRefreshTime = LocalizationManager.GetString("Status_NeverUpdated", "Not refreshed yet");

        IsElevated = NativeMethods.IsProcessElevated();
        _isDarkTheme = string.Equals(LocalizationManager.LoadThemePreference(), "Dark", StringComparison.OrdinalIgnoreCase);

        NavigateCommand = new RelayCommand(param =>
        {
            if (param is string page && !string.IsNullOrWhiteSpace(page))
            {
                CurrentPage = page;
            }
        });

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        CreatePairCommand = new AsyncRelayCommand(CreatePairAsync, () => !IsBusy && IsElevated);
        DeletePairCommand = new AsyncRelayCommand(
            async param =>
            {
                if (param is VirtualPortPair pair)
                {
                    await DeletePairAsync(pair);
                }
                else
                {
                    await DeleteSelectedPairAsync();
                }
            },
            param => !IsBusy && IsElevated && (param is VirtualPortPair || SelectedPair != null));
        DeleteAllPairsCommand = new AsyncRelayCommand(DeleteAllPairsAsync, () => !IsBusy && IsElevated && Pairs.Count > 0);
        InstallDriverCommand = new AsyncRelayCommand(InstallDriverAsync, () => !IsBusy && IsElevated);
        UninstallDriverCommand = new AsyncRelayCommand(UninstallDriverAsync, () => !IsBusy && IsElevated);
        TogglePairEnabledCommand = new AsyncRelayCommand(ToggleSelectedPairEnabledAsync, () => !IsBusy && IsElevated && SelectedPair != null);
        ExportProfileCommand = new AsyncRelayCommand(ExportProfileAsync, () => !IsBusy);
        ImportProfileCommand = new AsyncRelayCommand(ImportProfileAsync, () => !IsBusy && IsElevated);
        ToggleEmulateBaudCommand = new AsyncRelayCommand(ToggleEmulateBaudAsync, () => !IsBusy && SelectedPair != null);
        ToggleBridgeCommand = new AsyncRelayCommand(ToggleSelectedPairBridgeAsync, () => !IsBusy && IsSelectedPairHasPhysicalPort);
        RestartAsAdminCommand = new RelayCommand(RestartAsAdmin);

        ChangeLanguageCommand = new RelayCommand(param =>
        {
            if (param is string code)
            {
                LocalizationManager.ApplyLanguage(code);
            }
            else if (param is LanguageInfo lang)
            {
                LocalizationManager.ApplyLanguage(lang.Code);
            }
        });

        LocalizationManager.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged()
    {
        int? prevSelectedId = SelectedPair?.PairId;
        var prevMetrics = SelectedPairMemberMetrics.ToList();
        var prevDriverStatus = DriverStatus;

        OnPropertyChanged(nameof(CurrentLanguage));
        OnPropertyChanged(nameof(HasPairs));
        OnPropertyChanged(nameof(IsEmpty));

        // 强制重算 DriverStatus 绑定的 IValueConverter 文本
        DriverStatus = null;
        DriverStatus = prevDriverStatus;

        if (Pairs != null && Pairs.Count > 0)
        {
            Pairs = new ObservableCollection<VirtualPortPair>(Pairs);

            // 先置空再恢复 SelectedPair，强制 WPF 彻底重算所有详情页与拓扑区 Converter
            SelectedPair = null;
            SelectedPair = prevSelectedId.HasValue
                ? Pairs.FirstOrDefault(p => p.PairId == prevSelectedId.Value) ?? Pairs.FirstOrDefault()
                : Pairs.FirstOrDefault();

            SelectedPairMemberMetrics = new ObservableCollection<PortMetricsSnapshot>(prevMetrics);
            StatusText = LocalizationManager.Format("Status_ScanSuccess", Pairs.Count);
        }
        else
        {
            SelectedPair = null;
            SelectedPairMemberMetrics = new ObservableCollection<PortMetricsSnapshot>();
            StatusText = LocalizationManager.GetString("Status_Ready", "Ready");
        }

        OnPropertyChanged(nameof(SelectedPairBridgeStatusText));
        OnPropertyChanged(nameof(ToggleEnableButtonText));
        OnPropertyChanged(nameof(ToggleBaudPaceButtonText));
        OnPropertyChanged(nameof(ToggleBridgeButtonText));
    }

    /// <summary>
    /// 刷新当前系统中的虚拟串口配对与驱动状态
    /// </summary>
    public async Task RefreshAsync()
    {
        IsBusy = true;
        BusyMessage = LocalizationManager.GetString("Status_Scanning", "Scanning system ports and driver status...");
        StatusText = LocalizationManager.GetString("Status_Scanning", "Scanning...");

        try
        {
            // 若后台 VSerialBridge 服务在线，先同步远端运行中的桥接状态
            if (_bridgeService is RemoteOrLocalBridgeService remoteBridge)
            {
                await remoteBridge.SyncRemoteStatusAsync();
            }

            var pairList = await _vserialService.GetPairsAsync();
            var status = await _driverService.GetDriverStatusAsync();

            int? prevSelectedId = SelectedPair?.PairId;
            Pairs = new ObservableCollection<VirtualPortPair>(pairList);
            if (prevSelectedId.HasValue)
            {
                SelectedPair = Pairs.FirstOrDefault(p => p.PairId == prevSelectedId.Value) ?? Pairs.FirstOrDefault();
            }
            else if (Pairs.Count > 0)
            {
                SelectedPair = Pairs[0];
            }
            else
            {
                SelectedPair = null;
            }

            DriverStatus = status;
            LastRefreshTime = DateTime.Now.ToString("HH:mm:ss");
            StatusText = LocalizationManager.Format("Status_ScanSuccess", Pairs.Count);

            // 自动拉起已就绪但尚未运行的物理串口桥接会话
            foreach (var p in Pairs)
            {
                if (p.HasPhysicalPort &&
                    p.Status == PairStatus.Normal &&
                    !string.IsNullOrWhiteSpace(p.BridgeVirtualPortName) &&
                    !_bridgeService.IsBridgeRunning(p.PairId))
                {
                    await StartBridgeForChannelAsync(p, silentError: true);
                }
            }
            OnPropertyChanged(nameof(IsSelectedPairBridgeRunning));
            OnPropertyChanged(nameof(SelectedPairBridgeStatusText));
        }
        catch (Exception ex)
        {
            StatusText = LocalizationManager.Format("Status_ScanFailed", ex.Message);
            AlertFunc?.Invoke(
                LocalizationManager.Format("Status_ScanFailed", ex.Message),
                LocalizationManager.GetString("Prompt_Error", "Error")
            );
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 打开对话框并创建新的虚拟串口对
    /// </summary>
    public async Task CreatePairAsync()
    {
        if (ShowCreateChannelDialogFunc != null)
        {
            var chResult = await ShowCreateChannelDialogFunc();
            if (chResult == null)
            {
                return;
            }

            var (channelId, channelType, sourcePorts, targetPorts, emulateBaud, physicalPorts) = chResult.Value;

            IsBusy = true;
            IsBusyProgressDeterminate = true;
            BusyProgress = 5;
            BusyMessage = LocalizationManager.Format("Msg_CreatingChannel", channelType, channelId);
            BusyDetailMessage = LocalizationManager.GetString("Progress_Validating", "Validating port and channel conflicts...");
            StatusText = BusyDetailMessage;

            var channelProgress = new Progress<ChannelCreationProgress>(UpdateCreationProgress);

            try
            {
                VirtualPortPair created;
                if (channelType == ChannelType.Pair && sourcePorts.Count == 1 && targetPorts.Count == 1 && (physicalPorts == null || physicalPorts.Count == 0))
                {
                    created = await _vserialService.CreatePairAsync(channelId, sourcePorts[0], targetPorts[0], emulateBaud, default, channelProgress);
                    StatusText = LocalizationManager.Format("Msg_CreatePairSuccess", sourcePorts[0], targetPorts[0]);
                }
                else
                {
                    created = await _vserialService.CreateChannelAsync(channelId, channelType, sourcePorts, targetPorts, emulateBaud, null, physicalPorts, default, channelProgress);
                    StatusText = LocalizationManager.Format("Msg_CreateChannelSuccess", channelType, created.DisplayName);
                }

                await RefreshAsync();
            }
            catch (VSerialException ex)
            {
                StatusText = $"{LocalizationManager.GetString("Msg_CreatePairFailed")}: {ex.Message}";
                AlertFunc?.Invoke(ex.Message, LocalizationManager.GetString("Msg_CreatePairFailed"));
            }
            catch (Exception ex)
            {
                StatusText = $"{LocalizationManager.GetString("Prompt_Error")}: {ex.Message}";
                AlertFunc?.Invoke(ex.Message, LocalizationManager.GetString("Prompt_Error"));
            }
            finally
            {
                ResetBusyState();
            }

            return;
        }

        if (ShowCreateDialogFunc == null)
        {
            AlertFunc?.Invoke(
                LocalizationManager.GetString("Prompt_Alert", "Notice"),
                LocalizationManager.GetString("Prompt_Alert", "Notice")
            );
            return;
        }

        var result = await ShowCreateDialogFunc();
        if (result == null)
        {
            return; // 用户取消
        }

        var (pairId, portA, portB, emulateBaudRate) = result.Value;

        IsBusy = true;
        IsBusyProgressDeterminate = true;
        BusyProgress = 5;
        BusyMessage = LocalizationManager.Format("Msg_CreatingPair", pairId, portA, portB);
        BusyDetailMessage = LocalizationManager.GetString("Progress_Validating", "Validating port and channel conflicts...");
        StatusText = BusyDetailMessage;

        var creationProgress = new Progress<ChannelCreationProgress>(UpdateCreationProgress);

        try
        {
            await _vserialService.CreatePairAsync(pairId, portA, portB, emulateBaudRate, default, creationProgress);
            StatusText = LocalizationManager.Format("Msg_CreatePairSuccess", portA, portB);
            await RefreshAsync();
        }
        catch (VSerialException ex)
        {
            StatusText = $"{LocalizationManager.GetString("Msg_CreatePairFailed")}: {ex.Message}";
            AlertFunc?.Invoke(ex.Message, LocalizationManager.GetString("Msg_CreatePairFailed"));
        }
        catch (Exception ex)
        {
            StatusText = $"{LocalizationManager.GetString("Prompt_Error")}: {ex.Message}";
            AlertFunc?.Invoke(ex.Message, LocalizationManager.GetString("Prompt_Error"));
        }
        finally
        {
            ResetBusyState();
        }
    }

    /// <summary>
    /// 处理通道创建过程中的实时进度回调，更新进度条与双语步骤说明
    /// </summary>
    public void UpdateCreationProgress(ChannelCreationProgress progress)
    {
        string stageText = progress.Stage switch
        {
            ChannelCreationStage.Validating => LocalizationManager.GetString("Progress_Validating", progress.DefaultMessage),
            ChannelCreationStage.CreatingNode => LocalizationManager.Format("Progress_CreatingNode", progress.Detail ?? string.Empty),
            ChannelCreationStage.FallbackDriverUpdate => LocalizationManager.GetString("Progress_FallbackDriverUpdate", progress.DefaultMessage),
            ChannelCreationStage.ApplyingNames => LocalizationManager.GetString("Progress_ApplyingNames", progress.DefaultMessage),
            ChannelCreationStage.WaitingReady => LocalizationManager.GetString("Progress_WaitingReady", progress.DefaultMessage),
            ChannelCreationStage.Completed => LocalizationManager.GetString("Progress_Completed", progress.DefaultMessage),
            _ => progress.DefaultMessage
        };

        string formatted = progress.TotalSteps > 0
            ? LocalizationManager.Format("Progress_StepFormat", progress.StepIndex, progress.TotalSteps, stageText)
            : stageText;

        IsBusyProgressDeterminate = true;
        BusyProgress = progress.Percentage;
        BusyDetailMessage = formatted;
        StatusText = formatted;
    }

    private void ResetBusyState()
    {
        IsBusy = false;
        IsBusyProgressDeterminate = false;
        BusyProgress = 0;
        BusyDetailMessage = string.Empty;
    }

    /// <summary>
    /// 删除指定或选中的虚拟串口对
    /// </summary>
    public async Task DeleteSelectedPairAsync()
    {
        if (SelectedPair == null)
        {
            return;
        }

        await DeletePairAsync(SelectedPair);
    }

    /// <summary>
    /// 删除指定虚拟串口对
    /// </summary>
    public async Task DeletePairAsync(VirtualPortPair pair)
    {
        bool confirm = ConfirmFunc?.Invoke(
            LocalizationManager.Format("Msg_ConfirmDeletePair", pair.PairId, pair.DisplayName),
            LocalizationManager.GetString("Prompt_Confirm", "Confirm Delete")
        ) ?? true;

        if (!confirm)
        {
            return;
        }

        IsBusy = true;
        BusyMessage = LocalizationManager.Format("Msg_DeletingPair", pair.PairId, pair.DisplayName);
        StatusText = LocalizationManager.Format("Msg_DeletingPair", pair.PairId, pair.DisplayName);

        try
        {
            await _bridgeService.StopBridgeAsync(pair.PairId);
            await _vserialService.DeletePairAsync(pair.PairId);
            StatusText = LocalizationManager.Format("Msg_DeletePairSuccess", pair.PairId, pair.DisplayName);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StatusText = LocalizationManager.Format("Msg_DeletePairFailed", ex.Message);
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_DeletePairFailed", ex.Message),
                LocalizationManager.GetString("Prompt_Error")
            );
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 清除所有虚拟串口对
    /// </summary>
    public async Task DeleteAllPairsAsync()
    {
        bool confirm = ConfirmFunc?.Invoke(
            LocalizationManager.Format("Msg_ConfirmDeleteAll", Pairs.Count),
            LocalizationManager.GetString("Prompt_Warning", "Warning")
        ) ?? true;

        if (!confirm)
        {
            return;
        }

        IsBusy = true;
        BusyMessage = LocalizationManager.GetString("Msg_DeletingAll");
        StatusText = LocalizationManager.GetString("Msg_DeletingAll");

        try
        {
            await _bridgeService.StopAllAsync();
            await _vserialService.DeleteAllPairsAsync();
            StatusText = LocalizationManager.GetString("Msg_DeleteAllSuccess");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StatusText = LocalizationManager.Format("Msg_DeleteAllFailed", ex.Message);
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_DeleteAllFailed", ex.Message),
                LocalizationManager.GetString("Prompt_Error")
            );
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 安装/重新注册虚拟串口驱动与测试证书
    /// </summary>
    public async Task InstallDriverAsync()
    {
        IsBusy = true;
        BusyMessage = LocalizationManager.GetString("Msg_InstallingDriver");
        StatusText = LocalizationManager.GetString("Msg_InstallingDriver");

        try
        {
            await _driverService.InstallDriverAsync();
            StatusText = LocalizationManager.GetString("Msg_DriverInstallSuccess");
            AlertFunc?.Invoke(
                LocalizationManager.GetString("Msg_DriverInstallSuccess"),
                LocalizationManager.GetString("Prompt_Success")
            );
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StatusText = LocalizationManager.Format("Msg_DriverInstallFailed", ex.Message);
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_DriverInstallFailed", ex.Message),
                LocalizationManager.GetString("Prompt_Error")
            );
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 彻底卸载驱动程序
    /// </summary>
    public async Task UninstallDriverAsync()
    {
        bool confirm = ConfirmFunc?.Invoke(
            LocalizationManager.GetString("Msg_ConfirmUninstallDriver"),
            LocalizationManager.GetString("Prompt_Warning")
        ) ?? true;

        if (!confirm)
        {
            return;
        }

        IsBusy = true;
        BusyMessage = LocalizationManager.GetString("Msg_UninstallingDriver");
        StatusText = LocalizationManager.GetString("Msg_UninstallingDriver");

        try
        {
            await _driverService.UninstallDriverAsync();
            StatusText = LocalizationManager.GetString("Msg_DriverUninstallSuccess");
            AlertFunc?.Invoke(
                LocalizationManager.GetString("Msg_DriverUninstallSuccess"),
                LocalizationManager.GetString("Prompt_Success")
            );
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StatusText = LocalizationManager.Format("Msg_DriverUninstallFailed", ex.Message);
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_DriverUninstallFailed", ex.Message),
                LocalizationManager.GetString("Prompt_Error")
            );
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 拉取当前选中串口对双端的实时监控指标快照
    /// </summary>
    public async Task PollSelectedPairMetricsAsync()
    {
        var pair = SelectedPair;
        if (pair == null)
        {
            SelectedPortAMetrics = null;
            SelectedPortBMetrics = null;
            SelectedPairMemberMetrics = new ObservableCollection<PortMetricsSnapshot>();
            return;
        }

        try
        {
            var uniquePorts = pair.AllPorts
                .Where(p => !string.IsNullOrWhiteSpace(p.PortName))
                .GroupBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            var tasks = uniquePorts.Select(async port =>
            {
                var snap = await _monitorService.GetMetricsAsync(port.PortName);
                if (port.IsPhysicalBridge)
                {
                    snap.DisplayNameOverride = port.PhysicalPortName;
                    snap.IsPhysicalBridge = true;
                }
                return snap;
            }).ToList();

            var results = await Task.WhenAll(tasks);

            if (SelectedPair == pair)
            {
                SelectedPortAMetrics = results.Length > 0 ? results[0] : null;
                SelectedPortBMetrics = results.Length > 1 ? results[1] : null;
                SelectedPairMemberMetrics = new ObservableCollection<PortMetricsSnapshot>(results);
            }
        }
        catch
        {
            // 轮询期间端口可能正在重建或被移除，忽略瞬时异常
        }
    }

    /// <summary>
    /// 批量拉取所有虚拟串口的实时监控指标（用于 Monitor 监控总览页）
    /// </summary>
    public async Task PollAllPortsMetricsAsync()
    {
        var currentPairs = Pairs.ToList();
        if (currentPairs.Count == 0)
        {
            AllPortMetrics = new ObservableCollection<PortMetricsSnapshot>();
            return;
        }

        try
        {
            var uniquePorts = currentPairs
                .SelectMany(pair => pair.AllPorts)
                .Where(p => !string.IsNullOrWhiteSpace(p.PortName))
                .GroupBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            var tasks = uniquePorts.Select(async port =>
            {
                var snap = await _monitorService.GetMetricsAsync(port.PortName);
                if (port.IsPhysicalBridge)
                {
                    snap.DisplayNameOverride = port.PhysicalPortName;
                    snap.IsPhysicalBridge = true;
                }
                return snap;
            });

            var snapshots = await Task.WhenAll(tasks);
            AllPortMetrics = new ObservableCollection<PortMetricsSnapshot>(snapshots);
        }
        catch
        {
            // 轮询期间忽略瞬时设备变动异常
        }
    }

    /// <summary>
    /// 启停当前选中通道的物理硬件串口桥接会话
    /// </summary>
    public async Task ToggleSelectedPairBridgeAsync()
    {
        var pair = SelectedPair;
        if (pair == null || !pair.HasPhysicalPort)
        {
            return;
        }

        if (_bridgeService.IsBridgeRunning(pair.PairId))
        {
            await _bridgeService.StopBridgeAsync(pair.PairId);
            StatusText = LocalizationManager.Format("Msg_BridgeStopped", pair.PhysicalPortName ?? string.Empty);
        }
        else
        {
            await StartBridgeForChannelAsync(pair, silentError: false);
        }

        OnPropertyChanged(nameof(IsSelectedPairBridgeRunning));
        OnPropertyChanged(nameof(SelectedPairBridgeStatusText));
        OnPropertyChanged(nameof(ToggleBridgeButtonText));
    }

    /// <summary>
    /// 退出应用时释放全部物理串口桥接句柄
    /// </summary>
    public Task StopAllBridgesAsync() => _bridgeService.StopAllAsync();

    private async Task StartBridgeForChannelAsync(VirtualPortPair pair, bool silentError)
    {
        var bindings = pair.BridgeBindings
            .Select(b => (b.PhysicalPort, b.VirtualPort))
            .ToList();
        if (bindings.Count == 0)
        {
            return;
        }

        var peerPorts = pair.AllPorts
            .Where(p => !p.IsPhysicalBridge && !string.IsNullOrWhiteSpace(p.PortName))
            .Select(p => p.PortName)
            .ToList();

        try
        {
            await _bridgeService.StartBridgesAsync(
                pair.PairId,
                bindings,
                peerPorts);
            StatusText = LocalizationManager.Format(
                "Msg_BridgeStarted",
                string.Join(", ", bindings.Select(b => b.PhysicalPort)));
        }
        catch (Exception ex)
        {
            StatusText = LocalizationManager.Format("Msg_BridgeFailed", ex.Message);
            if (!silentError)
            {
                AlertFunc?.Invoke(
                    LocalizationManager.Format("Msg_BridgeFailed", ex.Message),
                    LocalizationManager.GetString("Prompt_Error", "Error"));
            }
        }
    }

    /// <summary>
    /// 启用或禁用当前选中的虚拟串口对
    /// </summary>
    public async Task ToggleSelectedPairEnabledAsync()
    {
        var pair = SelectedPair;
        if (pair == null)
        {
            return;
        }

        bool targetEnabled = pair.Status != PairStatus.Normal;
        IsBusy = true;
        BusyMessage = LocalizationManager.GetString("Status_Scanning", "Updating...");
        try
        {
            await _vserialService.SetPairEnabledAsync(pair.PairId, targetEnabled);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_ToggleEnableFailed", ex.Message),
                LocalizationManager.GetString("Prompt_Error", "Error")
            );
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 动态切换当前选中串口对双端的严格波特率仿真限速开关
    /// </summary>
    public async Task ToggleEmulateBaudAsync()
    {
        var pair = SelectedPair;
        if (pair == null)
        {
            return;
        }

        bool current = IsSelectedPairEmulateBaudEnabled;
        bool next = !current;

        var members = pair.AllPorts.ToList();
        foreach (var port in members)
        {
            if (!string.IsNullOrWhiteSpace(port.PortName))
            {
                await _monitorService.SetEmulateBaudRateAsync(port.PortName, next);
                port.EmulateBaudRate = next;
            }
        }

        // 立即同步兼容字段与界面反馈，再刷新驱动实测指标
        pair.PortA.EmulateBaudRate = next;
        pair.PortB.EmulateBaudRate = next;
        OnPropertyChanged(nameof(IsSelectedPairEmulateBaudEnabled));
        OnPropertyChanged(nameof(ToggleBaudPaceButtonText));
        StatusText = LocalizationManager.Format(
            next ? "Msg_BaudPaceEnabled" : "Msg_BaudPaceDisabled",
            pair.DisplayName);

        await PollSelectedPairMetricsAsync();
    }

    /// <summary>
    /// 导出当前所有虚拟串口对配置到 JSON 文件
    /// </summary>
    public async Task ExportProfileAsync()
    {
        string? filePath = ShowSaveFileDialogFunc?.Invoke();
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            await _vserialService.ExportProfileAsync(filePath);
            StatusText = LocalizationManager.Format("Msg_ExportSuccess", filePath);
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_ExportSuccess", filePath),
                LocalizationManager.GetString("Prompt_Success", "Success")
            );
        }
        catch (Exception ex)
        {
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_ExportFailed", ex.Message),
                LocalizationManager.GetString("Prompt_Error", "Error")
            );
        }
    }

    /// <summary>
    /// 从 JSON 配置文件批量导入并创建虚拟串口对
    /// </summary>
    public async Task ImportProfileAsync()
    {
        string? filePath = ShowOpenFileDialogFunc?.Invoke();
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        IsBusy = true;
        try
        {
            int count = await _vserialService.ImportProfileAsync(filePath);
            StatusText = LocalizationManager.Format("Msg_ImportSuccess", count);
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_ImportSuccess", count),
                LocalizationManager.GetString("Prompt_Success", "Success")
            );
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            AlertFunc?.Invoke(
                LocalizationManager.Format("Msg_ImportFailed", ex.Message),
                LocalizationManager.GetString("Prompt_Error", "Error")
            );
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 提升为管理员权限并重启应用
    /// </summary>
    public void RestartAsAdmin()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                exePath = Process.GetCurrentProcess().MainModule?.FileName;
            }

            if (!string.IsNullOrEmpty(exePath))
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = true,
                    Verb = "runas"
                };

                Process.Start(startInfo);
                System.Windows.Application.Current.Shutdown();
            }
        }
        catch (Exception ex)
        {
            AlertFunc?.Invoke(
                $"Failed to restart with administrator privileges: {ex.Message}",
                LocalizationManager.GetString("Prompt_Error")
            );
        }
    }
}
