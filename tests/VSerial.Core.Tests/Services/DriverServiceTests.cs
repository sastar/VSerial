using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Exceptions;
using VSerial.Core.Models;
using VSerial.Core.Services;
using Xunit;

namespace VSerial.Core.Tests.Services;

/// <summary>
/// 驱动管理服务状态查询与权限验证单元测试
/// </summary>
public class DriverServiceTests
{
    private readonly IVSerialService _vserialService = new VSerialService();
    private readonly IDriverService _driverService;

    public DriverServiceTests()
    {
        _driverService = new DriverService(_vserialService);
    }

    [Fact]
    public async Task GetDriverStatusAsync_ShouldReturnNonNullStatus()
    {
        // 查询驱动状态
        var status = await _driverService.GetDriverStatusAsync();

        // 验证返回状态对象不为 null 且包含描述信息
        Assert.NotNull(status);
        Assert.False(string.IsNullOrWhiteSpace(status.StatusMessage));
        Assert.True(status.ActivePairsCount >= 0);
    }

    [Fact]
    public async Task GetDriverStatusAsync_WhenPairRunning_ShouldReturnRunning()
    {
        var fakePairs = new List<VirtualPortPair>
        {
            new()
            {
                PairId = 1,
                HasPortA = true,
                HasPortB = true,
                PortA = new VirtualPortInfo { PairId = 1, PortName = "COM10", Role = PortRole.RoleA, IsStarted = true },
                PortB = new VirtualPortInfo { PairId = 1, PortName = "COM11", Role = PortRole.RoleB, IsStarted = true }
            }
        };
        var service = new TestableDriverService(new FakeVSerialService(fakePairs), isInstalledInStore: false);

        var status = await service.GetDriverStatusAsync();

        Assert.True(status.IsInstalled);
        Assert.Equal(DriverOperationalStatus.Running, status.OperationalStatus);
        Assert.Equal(1, status.ActivePairsCount);
    }

    [Fact]
    public async Task GetDriverStatusAsync_WhenPairsExistButNotReady_ShouldReturnInstalledIdle()
    {
        var fakePairs = new List<VirtualPortPair>
        {
            new()
            {
                PairId = 2,
                HasPortA = true,
                HasPortB = true,
                PortA = new VirtualPortInfo { PairId = 2, PortName = "COM12", Role = PortRole.RoleA, IsStarted = false },
                PortB = new VirtualPortInfo { PairId = 2, PortName = "COM13", Role = PortRole.RoleB, IsStarted = false }
            }
        };
        var service = new TestableDriverService(new FakeVSerialService(fakePairs), isInstalledInStore: false);

        var status = await service.GetDriverStatusAsync();

        Assert.True(status.IsInstalled);
        Assert.Equal(DriverOperationalStatus.InstalledIdle, status.OperationalStatus);
        Assert.Equal(1, status.ActivePairsCount);
    }

    [Fact]
    public async Task GetDriverStatusAsync_WhenNoPairsAndInDriverStore_ShouldReturnInstalledIdle()
    {
        var service = new TestableDriverService(new FakeVSerialService([]), isInstalledInStore: true);

        var status = await service.GetDriverStatusAsync();

        Assert.True(status.IsInstalled);
        Assert.Equal(DriverOperationalStatus.InstalledIdle, status.OperationalStatus);
        Assert.Equal(0, status.ActivePairsCount);
    }

    [Fact]
    public async Task GetDriverStatusAsync_WhenNoPairsAndNotInDriverStore_ShouldReturnNotInstalled()
    {
        var service = new TestableDriverService(new FakeVSerialService([]), isInstalledInStore: false);

        var status = await service.GetDriverStatusAsync();

        Assert.False(status.IsInstalled);
        Assert.Equal(DriverOperationalStatus.NotInstalled, status.OperationalStatus);
        Assert.Equal(0, status.ActivePairsCount);
    }

    [Fact]
    public async Task InstallDriverAsync_WithoutAdmin_ShouldThrowAccessDenied()
    {
        // 如果当前未以管理员提权运行，应拦截并抛出 AccessDenied
        if (!VSerial.Interop.NativeMethods.IsProcessElevated())
        {
            var ex = await Assert.ThrowsAsync<VSerialException>(() =>
                _driverService.InstallDriverAsync());

            Assert.Equal(VSerialErrorCode.AccessDenied, ex.ErrorCode);
            Assert.Contains("权限不足", ex.Message);
        }
    }

    [Fact]
    public async Task UninstallDriverAsync_WithoutAdmin_ShouldThrowAccessDenied()
    {
        // 如果当前未以管理员提权运行，应拦截并抛出 AccessDenied
        if (!VSerial.Interop.NativeMethods.IsProcessElevated())
        {
            var ex = await Assert.ThrowsAsync<VSerialException>(() =>
                _driverService.UninstallDriverAsync());

            Assert.Equal(VSerialErrorCode.AccessDenied, ex.ErrorCode);
            Assert.Contains("权限不足", ex.Message);
        }
    }

    /// <summary>
    /// 覆写 DriverStore 检测逻辑以便在单元测试中稳定模拟四种驱动状态
    /// </summary>
    private sealed class TestableDriverService : DriverService
    {
        private readonly bool _isInstalledInStore;

        public TestableDriverService(IVSerialService vserialService, bool isInstalledInStore)
            : base(vserialService)
        {
            _isInstalledInStore = isInstalledInStore;
        }

        protected override bool IsDriverInstalledInStore(string? infPath) => _isInstalledInStore;
    }

    /// <summary>
    /// 内存级虚拟串口服务替身，避免单元测试依赖本机设备管理器状态
    /// </summary>
    private sealed class FakeVSerialService : IVSerialService
    {
        private readonly List<VirtualPortPair> _pairs;

        public FakeVSerialService(List<VirtualPortPair> pairs)
        {
            _pairs = pairs;
        }

        public Task<IReadOnlyList<VirtualPortPair>> GetPairsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VirtualPortPair>>(_pairs);

        public Task<VirtualPortPair?> GetPairByIdAsync(int pairId, CancellationToken cancellationToken = default)
            => Task.FromResult(_pairs.FirstOrDefault(p => p.PairId == pairId));

        public Task<VirtualPortPair> CreatePairAsync(int pairId, string portA, string portB, bool emulateBaudRate = false, CancellationToken cancellationToken = default, IProgress<ChannelCreationProgress>? progress = null)
            => throw new NotSupportedException();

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
            => throw new NotSupportedException();

        public Task ExportProfileAsync(string filePath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> ImportProfileAsync(string filePath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeletePairAsync(int pairId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeleteAllPairsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<(int nextPairId, string suggestedPortA, string suggestedPortB)> SuggestNextPairAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((1, "COM10", "COM11"));

        public Task<ISet<string>> GetOccupiedPortsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<ISet<string>>(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }
}
