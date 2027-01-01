using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Models;
using VSerial.Core.Services;
using VSerial.UI.ViewModels;
using Xunit;

namespace VSerial.UI.Tests.ViewModels;

/// <summary>
/// 主界面视图模型单元测试，覆盖行内带参删除、选中项删除、清空与驱动生命周期命令
/// </summary>
public class MainViewModelTests
{
    private static VirtualPortPair CreatePair(int id, string portA, string portB, bool started = true)
    {
        return new VirtualPortPair
        {
            PairId = id,
            HasPortA = true,
            HasPortB = true,
            PortA = new VirtualPortInfo { PairId = id, PortName = portA, Role = PortRole.RoleA, IsStarted = started },
            PortB = new VirtualPortInfo { PairId = id, PortName = portB, Role = PortRole.RoleB, IsStarted = started }
        };
    }

    [Fact]
    public async Task RefreshAsync_ShouldPopulatePairsAndDriverStatus()
    {
        var serialService = new FakeVSerialService([CreatePair(1, "COM10", "COM11")]);
        var driverService = new FakeDriverService();
        var vm = new MainViewModel(serialService, driverService);

        await vm.RefreshAsync();

        Assert.Single(vm.Pairs);
        Assert.True(vm.HasPairs);
        Assert.False(vm.IsEmpty);
        Assert.NotNull(vm.DriverStatus);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void DeletePairCommand_CanExecute_WithRowParameterWithoutSelection()
    {
        var pair = CreatePair(1, "COM10", "COM11");
        var vm = new MainViewModel(new FakeVSerialService([pair]), new FakeDriverService())
        {
            IsElevated = true,
            SelectedPair = null
        };

        // 无参数且未选中行时不可执行
        Assert.False(vm.DeletePairCommand.CanExecute(null));
        // 传入行对象时，即便未先选中该行也应可执行
        Assert.True(vm.DeletePairCommand.CanExecute(pair));

        // 非管理员权限时均不可执行
        vm.IsElevated = false;
        Assert.False(vm.DeletePairCommand.CanExecute(pair));
    }

    [Fact]
    public async Task DeletePairCommand_WithRowParameter_ShouldDeleteSpecifiedPair()
    {
        var pair1 = CreatePair(1, "COM10", "COM11");
        var pair2 = CreatePair(2, "COM12", "COM13");
        var serialService = new FakeVSerialService([pair1, pair2]);
        var vm = new MainViewModel(serialService, new FakeDriverService())
        {
            IsElevated = true,
            SelectedPair = pair1,
            ConfirmFunc = (_, _) => true
        };

        // 通过 CommandParameter 传入 pair2，应删除 pair2 而非选中的 pair1
        vm.DeletePairCommand.Execute(pair2);
        await serialService.WaitForDeleteAsync();

        Assert.Equal(2, serialService.LastDeletedPairId);
        Assert.Single(serialService.Pairs);
        Assert.Equal(1, serialService.Pairs[0].PairId);
    }

    [Fact]
    public async Task DeletePairCommand_WithoutParameter_ShouldDeleteSelectedPair()
    {
        var pair1 = CreatePair(1, "COM10", "COM11");
        var pair2 = CreatePair(2, "COM12", "COM13");
        var serialService = new FakeVSerialService([pair1, pair2]);
        var vm = new MainViewModel(serialService, new FakeDriverService())
        {
            IsElevated = true,
            SelectedPair = pair1,
            ConfirmFunc = (_, _) => true
        };

        vm.DeletePairCommand.Execute(null);
        await serialService.WaitForDeleteAsync();

        Assert.Equal(1, serialService.LastDeletedPairId);
        Assert.Single(serialService.Pairs);
        Assert.Equal(2, serialService.Pairs[0].PairId);
    }

    [Fact]
    public async Task DeletePairAsync_WhenUserCancels_ShouldNotCallService()
    {
        var pair = CreatePair(1, "COM10", "COM11");
        var serialService = new FakeVSerialService([pair]);
        var vm = new MainViewModel(serialService, new FakeDriverService())
        {
            IsElevated = true,
            ConfirmFunc = (_, _) => false
        };

        await vm.DeletePairAsync(pair);

        Assert.Null(serialService.LastDeletedPairId);
        Assert.Single(serialService.Pairs);
    }

    [Fact]
    public async Task DeleteAllPairsAsync_ShouldClearAllWhenConfirmed()
    {
        var serialService = new FakeVSerialService([CreatePair(1, "COM10", "COM11"), CreatePair(2, "COM12", "COM13")]);
        var vm = new MainViewModel(serialService, new FakeDriverService())
        {
            IsElevated = true,
            ConfirmFunc = (_, _) => true
        };

        await vm.DeleteAllPairsAsync();

        Assert.True(serialService.DeleteAllCalled);
        Assert.Empty(vm.Pairs);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task InstallAndUninstallDriverAsync_ShouldInvokeDriverService()
    {
        var serialService = new FakeVSerialService([]);
        var driverService = new FakeDriverService();
        var vm = new MainViewModel(serialService, driverService)
        {
            IsElevated = true,
            ConfirmFunc = (_, _) => true,
            AlertFunc = (_, _) => { }
        };

        await vm.InstallDriverAsync();
        Assert.True(driverService.InstallCalled);
        Assert.False(vm.IsBusy);

        await vm.UninstallDriverAsync();
        Assert.True(driverService.UninstallCalled);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task PollSelectedPairMetricsAsync_ShouldPopulateMetricsForBothEnds()
    {
        var pair = CreatePair(1, "COM10", "COM11");
        var monitor = new FakePortMonitorService();
        var vm = new MainViewModel(new FakeVSerialService([pair]), new FakeDriverService(), monitor)
        {
            SelectedPair = pair
        };

        await vm.PollSelectedPairMetricsAsync();

        Assert.NotNull(vm.SelectedPortAMetrics);
        Assert.NotNull(vm.SelectedPortBMetrics);
        Assert.Equal("COM10", vm.SelectedPortAMetrics!.PortName);
        Assert.Equal("COM11", vm.SelectedPortBMetrics!.PortName);
        Assert.Equal(2, vm.SelectedPairMemberMetrics.Count);
        Assert.Single(vm.SelectedPairSourcePorts);
        Assert.Single(vm.SelectedPairTargetPorts);
        Assert.Equal("COM10", vm.SelectedPairSourcePorts[0].PortName);
        Assert.Equal("COM11", vm.SelectedPairTargetPorts[0].PortName);
        Assert.True(vm.HasSelectedPair);
    }

    [Fact]
    public async Task ToggleEmulateBaudAsync_ShouldUpdateBothEnds()
    {
        var pair = CreatePair(1, "COM10", "COM11");
        var monitor = new FakePortMonitorService();
        var vm = new MainViewModel(new FakeVSerialService([pair]), new FakeDriverService(), monitor)
        {
            SelectedPair = pair
        };

        await vm.ToggleEmulateBaudAsync();

        Assert.Equal(2, monitor.EmulateCalls);
        Assert.True(monitor.LastEmulateValue);
        Assert.True(vm.IsSelectedPairEmulateBaudEnabled);
        Assert.Contains("COM10 <-> COM11", vm.StatusText);

        await vm.ToggleEmulateBaudAsync();

        Assert.Equal(4, monitor.EmulateCalls);
        Assert.False(monitor.LastEmulateValue);
        Assert.False(vm.IsSelectedPairEmulateBaudEnabled);
        Assert.Contains("COM10 <-> COM11", vm.StatusText);
    }

    [Fact]
    public void IsSelectedPairDisabled_WhenPairDisabled_ShouldReturnTrue()
    {
        var disabledPair = new VirtualPortPair
        {
            PairId = 1,
            HasPortA = true,
            HasPortB = true,
            PortA = new VirtualPortInfo { PairId = 1, PortName = "COM10", IsStarted = false, ProblemCode = VirtualPortInfo.ProblemCodeDisabled },
            PortB = new VirtualPortInfo { PairId = 1, PortName = "COM11", IsStarted = false, ProblemCode = VirtualPortInfo.ProblemCodeDisabled }
        };

        var vm = new MainViewModel(new FakeVSerialService([disabledPair]), new FakeDriverService())
        {
            SelectedPair = disabledPair
        };

        Assert.Equal(PairStatus.Disabled, disabledPair.Status);
        Assert.True(vm.IsSelectedPairDisabled);
    }

    [Fact]
    public async Task SplitChannel_ShouldPollAndToggleBaudPacingForAllThreePorts()
    {
        var split = new VirtualPortPair
        {
            PairId = 3,
            ChannelType = ChannelType.Split,
            Ports = new List<VirtualPortInfo>
            {
                new() { PairId = 3, PortName = "COM40", Role = PortRole.RoleA, ChannelType = ChannelType.Split, IsStarted = true },
                new() { PairId = 3, PortName = "COM41", Role = PortRole.RoleB, ChannelType = ChannelType.Split, IsStarted = true },
                new() { PairId = 3, PortName = "COM42", Role = PortRole.RoleB, ChannelType = ChannelType.Split, IsStarted = true }
            }
        };

        var monitor = new FakePortMonitorService();
        var vm = new MainViewModel(new FakeVSerialService([split]), new FakeDriverService(), monitor)
        {
            SelectedPair = split
        };

        Assert.Single(vm.SelectedPairSourcePorts);
        Assert.Equal(2, vm.SelectedPairTargetPorts.Count);
        Assert.True(vm.HasSelectedPairTargetPorts);

        await vm.PollSelectedPairMetricsAsync();
        Assert.Equal(3, vm.SelectedPairMemberMetrics.Count);

        await vm.ToggleEmulateBaudAsync();
        Assert.Equal(3, monitor.EmulateCalls);
        Assert.True(vm.IsSelectedPairEmulateBaudEnabled);
    }

    [Fact]
    public async Task HardwareBridge_ShouldStartAndStopViaToggleCommand()
    {
        var hwSplit = new VirtualPortPair
        {
            PairId = 9,
            ChannelType = ChannelType.Split,
            PhysicalPortName = "COM3",
            Ports = new List<VirtualPortInfo>
            {
                new() { PairId = 9, PortName = "COM250", Role = PortRole.RoleA, ChannelType = ChannelType.Split, IsStarted = true, PhysicalPortName = "COM3" },
                new() { PairId = 9, PortName = "COM10", Role = PortRole.RoleB, ChannelType = ChannelType.Split, IsStarted = true },
                new() { PairId = 9, PortName = "COM11", Role = PortRole.RoleB, ChannelType = ChannelType.Split, IsStarted = true }
            }
        };

        var fakeBridge = new FakeHardwareBridgeService();
        var vm = new MainViewModel(new FakeVSerialService([hwSplit]), new FakeDriverService(), new FakePortMonitorService(), fakeBridge)
        {
            SelectedPair = hwSplit
        };

        Assert.True(vm.IsSelectedPairHasPhysicalPort);
        Assert.False(vm.IsSelectedPairBridgeRunning);
        Assert.Equal("[HW] COM3 -> COM10, COM11", hwSplit.DisplayName);

        await vm.ToggleSelectedPairBridgeAsync();
        Assert.True(vm.IsSelectedPairBridgeRunning);
        Assert.Equal("COM3", fakeBridge.LastPhysicalPort);
        Assert.Equal("COM250", fakeBridge.LastVirtualPort);

        await vm.ToggleSelectedPairBridgeAsync();
        Assert.False(vm.IsSelectedPairBridgeRunning);

        // 轮询监控指标时，内部桥接端口 COM250 应映射显示为真实物理端口名 COM3
        await vm.PollSelectedPairMetricsAsync();
        var hwMetric = vm.SelectedPairMemberMetrics.First(m => m.PortName == "COM250");
        Assert.True(hwMetric.IsPhysicalBridge);
        Assert.Equal("COM3", hwMetric.DisplayPortName);
    }

    [Fact]
    public void LanguageSwitch_ShouldUpdateDynamicButtonAndStatusTexts()
    {
        string origLang = VSerial.UI.Localization.LocalizationManager.CurrentLanguageCode;
        var pair = CreatePair(1, "COM10", "COM11");
        var vm = new MainViewModel(new FakeVSerialService([pair]), new FakeDriverService())
        {
            Pairs = new System.Collections.ObjectModel.ObservableCollection<VirtualPortPair> { pair },
            SelectedPair = pair
        };

        try
        {
            VSerial.UI.Localization.LocalizationManager.ApplyLanguage("zh-CN", savePreference: false);
            Assert.Equal("禁用", vm.ToggleEnableButtonText);
            Assert.Equal("波特率限速: 关", vm.ToggleBaudPaceButtonText);
            Assert.Equal("启动桥接", vm.ToggleBridgeButtonText);
            Assert.Equal("桥接已停止", vm.SelectedPairBridgeStatusText);
            Assert.Contains("扫描完成", vm.StatusText);

            VSerial.UI.Localization.LocalizationManager.ApplyLanguage("en-US", savePreference: false);
            Assert.Equal("Disable", vm.ToggleEnableButtonText);
            Assert.Equal("Baud Pacing: OFF", vm.ToggleBaudPaceButtonText);
            Assert.Equal("Start Bridge", vm.ToggleBridgeButtonText);
            Assert.Equal("Bridge Stopped", vm.SelectedPairBridgeStatusText);
            Assert.Contains("Scan complete", vm.StatusText);
        }
        finally
        {
            VSerial.UI.Localization.LocalizationManager.ApplyLanguage(origLang, savePreference: false);
        }
    }

    [Fact]
    public async Task ExportAndImportProfileAsync_ShouldInvokeService()
    {
        var serialService = new FakeVSerialService([CreatePair(1, "COM10", "COM11")]);
        var vm = new MainViewModel(serialService, new FakeDriverService())
        {
            IsElevated = true,
            ShowSaveFileDialogFunc = () => "export.json",
            ShowOpenFileDialogFunc = () => "import.json",
            AlertFunc = (_, _) => { }
        };

        await vm.ExportProfileAsync();
        Assert.Equal("export.json", serialService.LastExportPath);

        await vm.ImportProfileAsync();
        Assert.Equal("import.json", serialService.LastImportPath);
    }

    [Fact]
    public async Task ToggleSelectedPairEnabledAsync_ShouldDisableWhenNormal()
    {
        var pair = CreatePair(1, "COM10", "COM11", started: true);
        var serialService = new FakeVSerialService([pair]);
        var vm = new MainViewModel(serialService, new FakeDriverService())
        {
            IsElevated = true,
            SelectedPair = pair
        };

        await vm.ToggleSelectedPairEnabledAsync();

        Assert.Equal(1, serialService.LastToggledPairId);
        Assert.False(serialService.LastToggledEnabled);
    }

    [Fact]
    public void NavigateCommand_ShouldSwitchActivePageFlags()
    {
        var vm = new MainViewModel(new FakeVSerialService([]), new FakeDriverService());

        Assert.True(vm.IsPortsPage);
        Assert.False(vm.IsMonitorPage);

        vm.NavigateCommand.Execute("Monitor");
        Assert.True(vm.IsMonitorPage);
        Assert.False(vm.IsPortsPage);

        vm.NavigateCommand.Execute("Driver");
        Assert.True(vm.IsDriverPage);

        vm.NavigateCommand.Execute("Settings");
        Assert.True(vm.IsSettingsPage);
    }

    [Fact]
    public async Task PollAllPortsMetricsAsync_ShouldCollectMetricsForAllPairs()
    {
        var pairs = new List<VirtualPortPair>
        {
            CreatePair(1, "COM10", "COM11"),
            CreatePair(2, "COM12", "COM13")
        };
        var vm = new MainViewModel(new FakeVSerialService(pairs), new FakeDriverService(), new FakePortMonitorService())
        {
            Pairs = new System.Collections.ObjectModel.ObservableCollection<VirtualPortPair>(pairs)
        };

        await vm.PollAllPortsMetricsAsync();

        Assert.Equal(4, vm.AllPortMetrics.Count);
        Assert.True(vm.HasMonitorPorts);
        Assert.False(vm.IsMonitorEmpty);
    }

    [Fact]
    public void ThemeAndPollInterval_ShouldRaiseNotifications()
    {
        var vm = new MainViewModel(new FakeVSerialService([]), new FakeDriverService());
        bool origTheme = vm.IsDarkTheme;
        int notifiedInterval = 0;
        vm.PollIntervalChanged += ms => notifiedInterval = ms;

        try
        {
            vm.IsDarkTheme = !origTheme;
            Assert.Equal(!origTheme, vm.IsDarkTheme);

            vm.PollIntervalMs = 250;
            Assert.Equal(250, vm.PollIntervalMs);
            Assert.Equal(250, notifiedInterval);
        }
        finally
        {
            vm.IsDarkTheme = origTheme;
        }
    }

    [Fact]
    public async Task CreatePairAsync_ShouldReportDeterminateProgressAndResetWhenFinished()
    {
        var vserial = new FakeVSerialService(new List<VirtualPortPair>());
        var vm = new MainViewModel(vserial, new FakeDriverService(), new FakePortMonitorService())
        {
            ShowCreateDialogFunc = () => Task.FromResult<(int, string, string, bool)?>((3, "COM20", "COM21", false))
        };

        var capturedPercentages = new List<double>();
        var capturedDetails = new List<string>();
        vserial.OnCreatePairProgress = p =>
        {
            p.Report(new ChannelCreationProgress
            {
                StepIndex = 2,
                TotalSteps = 5,
                Stage = ChannelCreationStage.CreatingNode,
                Detail = "COM20",
                DefaultMessage = "正在注册并安装设备节点 COM20..."
            });
            capturedPercentages.Add(vm.BusyProgress);
            capturedDetails.Add(vm.BusyDetailMessage);
        };

        await vm.CreatePairAsync();

        // 注意：Progress<T> 在无 SynchronizationContext 的测试线程上通过线程池回调，此处直接验证 UpdateCreationProgress 行为与最终复位
        vm.UpdateCreationProgress(new ChannelCreationProgress
        {
            StepIndex = 3,
            TotalSteps = 5,
            Stage = ChannelCreationStage.CreatingNode,
            Detail = "COM21",
            DefaultMessage = "正在注册并安装设备节点 COM21..."
        });
        Assert.True(vm.IsBusyProgressDeterminate);
        Assert.Equal(60.0, vm.BusyProgress);
        Assert.Equal("60%", vm.BusyProgressText);
        Assert.Contains("3/5", vm.BusyDetailMessage);
        Assert.Contains("COM21", vm.BusyDetailMessage);

        // 再次执行完整创建流程，确认完成后全部进度状态复位
        vserial.OnCreatePairProgress = null;
        await vm.CreatePairAsync();
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsBusyProgressDeterminate);
        Assert.Equal(0.0, vm.BusyProgress);
        Assert.Equal(string.Empty, vm.BusyDetailMessage);
    }

    /// <summary>
    /// 用于 MainViewModel 测试的内存级虚拟串口服务替身
    /// </summary>
    private sealed class FakeVSerialService : IVSerialService
    {
        public List<VirtualPortPair> Pairs { get; }
        public int? LastDeletedPairId { get; private set; }
        public bool DeleteAllCalled { get; private set; }
        public int? LastToggledPairId { get; private set; }
        public bool? LastToggledEnabled { get; private set; }
        public string? LastExportPath { get; private set; }
        public string? LastImportPath { get; private set; }
        public Action<IProgress<ChannelCreationProgress>>? OnCreatePairProgress { get; set; }

        private readonly TaskCompletionSource _deleteCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeVSerialService(List<VirtualPortPair> pairs)
        {
            Pairs = pairs;
        }

        public async Task WaitForDeleteAsync()
        {
            var finished = await Task.WhenAny(_deleteCompleted.Task, Task.Delay(2000));
            Assert.Same(_deleteCompleted.Task, finished);
        }

        public Task<IReadOnlyList<VirtualPortPair>> GetPairsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VirtualPortPair>>(Pairs.ToList());

        public Task<VirtualPortPair?> GetPairByIdAsync(int pairId, CancellationToken cancellationToken = default)
            => Task.FromResult(Pairs.FirstOrDefault(p => p.PairId == pairId));

        public Task<VirtualPortPair> CreatePairAsync(int pairId, string portA, string portB, bool emulateBaudRate = false, CancellationToken cancellationToken = default, IProgress<ChannelCreationProgress>? progress = null)
        {
            if (progress != null)
            {
                OnCreatePairProgress?.Invoke(progress);
            }
            var created = CreatePair(pairId, portA, portB);
            Pairs.Add(created);
            return Task.FromResult(created);
        }

        public Task<VirtualPortPair> CreateChannelAsync(
            int channelId,
            ChannelType channelType,
            IReadOnlyList<string> sourcePorts,
            IReadOnlyList<string> targetPorts,
            bool emulateBaudRate = false,
            string? physicalPortName = null,
            IReadOnlyList<string>? physicalPorts = null,
            CancellationToken cancellationToken = default,
            IProgress<ChannelCreationProgress>? progress = null)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetPhysicalPortsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        public Task SetPairEnabledAsync(int pairId, bool enabled, CancellationToken cancellationToken = default)
        {
            LastToggledPairId = pairId;
            LastToggledEnabled = enabled;
            return Task.CompletedTask;
        }

        public Task ExportProfileAsync(string filePath, CancellationToken cancellationToken = default)
        {
            LastExportPath = filePath;
            return Task.CompletedTask;
        }

        public Task<int> ImportProfileAsync(string filePath, CancellationToken cancellationToken = default)
        {
            LastImportPath = filePath;
            return Task.FromResult(1);
        }

        public Task DeletePairAsync(int pairId, CancellationToken cancellationToken = default)
        {
            LastDeletedPairId = pairId;
            Pairs.RemoveAll(p => p.PairId == pairId);
            _deleteCompleted.TrySetResult();
            return Task.CompletedTask;
        }

        public Task DeleteAllPairsAsync(CancellationToken cancellationToken = default)
        {
            DeleteAllCalled = true;
            Pairs.Clear();
            return Task.CompletedTask;
        }

        public Task<(int nextPairId, string suggestedPortA, string suggestedPortB)> SuggestNextPairAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((1, "COM10", "COM11"));

        public Task<ISet<string>> GetOccupiedPortsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<ISet<string>>(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 用于 MainViewModel 测试的驱动管理服务替身
    /// </summary>
    private sealed class FakeDriverService : IDriverService
    {
        public bool InstallCalled { get; private set; }
        public bool UninstallCalled { get; private set; }

        public Task<DriverStatusInfo> GetDriverStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DriverStatusInfo
            {
                IsInstalled = true,
                OperationalStatus = DriverOperationalStatus.Running,
                StatusMessage = "Running"
            });

        public Task InstallDriverAsync(string? customInfPath = null, CancellationToken cancellationToken = default)
        {
            InstallCalled = true;
            return Task.CompletedTask;
        }

        public Task UninstallDriverAsync(string? customInfPath = null, CancellationToken cancellationToken = default)
        {
            UninstallCalled = true;
            return Task.CompletedTask;
        }

        public string? FindDefaultInfPath() => null;
    }

    /// <summary>
    /// 用于 MainViewModel 测试的内存级实时监控服务替身
    /// </summary>
    private sealed class FakePortMonitorService : IPortMonitorService
    {
        public int EmulateCalls { get; private set; }
        public bool LastEmulateValue { get; private set; }

        public Task<PortMetricsSnapshot> GetMetricsAsync(string portName, CancellationToken cancellationToken = default)
            => Task.FromResult(new PortMetricsSnapshot
            {
                PortName = portName,
                IsAvailable = true,
                IsOpen = true,
                BaudRate = 115200,
                EmulateBaudRate = LastEmulateValue
            });

        public Task<bool> SetEmulateBaudRateAsync(string portName, bool enabled, CancellationToken cancellationToken = default)
        {
            EmulateCalls++;
            LastEmulateValue = enabled;
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// 用于 MainViewModel 测试的内存级物理串口桥接服务替身
    /// </summary>
    private sealed class FakeHardwareBridgeService : IHardwarePortBridgeService
    {
        private readonly HashSet<int> _running = new();
        public string? LastPhysicalPort { get; private set; }
        public string? LastVirtualPort { get; private set; }
        public event Action<int, bool, string?>? BridgeStateChanged;

        public Task StartBridgeAsync(int channelId, string physicalPort, string virtualBridgePort, IReadOnlyList<string> peerVirtualPorts, CancellationToken cancellationToken = default)
            => StartBridgesAsync(channelId, new[] { (physicalPort, virtualBridgePort) }, peerVirtualPorts, cancellationToken);

        public Task StartBridgesAsync(int channelId, IReadOnlyList<(string PhysicalPort, string VirtualBridgePort)> bindings, IReadOnlyList<string> peerVirtualPorts, CancellationToken cancellationToken = default)
        {
            _running.Add(channelId);
            if (bindings.Count > 0)
            {
                LastPhysicalPort = bindings[0].PhysicalPort;
                LastVirtualPort = bindings[0].VirtualBridgePort;
            }
            BridgeStateChanged?.Invoke(channelId, true, null);
            return Task.CompletedTask;
        }

        public Task StopBridgeAsync(int channelId)
        {
            _running.Remove(channelId);
            BridgeStateChanged?.Invoke(channelId, false, null);
            return Task.CompletedTask;
        }

        public Task StopAllAsync()
        {
            _running.Clear();
            return Task.CompletedTask;
        }

        public bool IsBridgeRunning(int channelId) => _running.Contains(channelId);
        public string? GetBridgeError(int channelId) => null;
        public void Dispose() => _running.Clear();
    }
}
