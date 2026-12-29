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

    /// <summary>
    /// 用于 MainViewModel 测试的内存级虚拟串口服务替身
    /// </summary>
    private sealed class FakeVSerialService : IVSerialService
    {
        public List<VirtualPortPair> Pairs { get; }
        public int? LastDeletedPairId { get; private set; }
        public bool DeleteAllCalled { get; private set; }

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

        public Task<VirtualPortPair> CreatePairAsync(int pairId, string portA, string portB, CancellationToken cancellationToken = default)
        {
            var created = CreatePair(pairId, portA, portB);
            Pairs.Add(created);
            return Task.FromResult(created);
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
}
