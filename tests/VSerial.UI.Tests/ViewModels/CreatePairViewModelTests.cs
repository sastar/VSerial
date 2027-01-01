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
/// 新建虚拟串口对向导视图模型单元测试，覆盖初始化推荐、PairId 冲突及端口校验逻辑
/// </summary>
public class CreatePairViewModelTests
{
    [Fact]
    public async Task InitializeAsync_ShouldApplySuggestedValuesAndFilterOccupiedPorts()
    {
        var existing = new List<VirtualPortPair>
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
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COM1", "COM10", "COM11" };
        var vm = new CreatePairViewModel(new FakeVSerialService(existing, occupied, (2, "COM12", "COM13")));

        await vm.InitializeAsync();

        Assert.Equal(2, vm.PairId);
        Assert.Equal("COM12", vm.PortA);
        Assert.Equal("COM13", vm.PortB);
        Assert.DoesNotContain("COM1", vm.AvailablePorts);
        Assert.DoesNotContain("COM10", vm.AvailablePorts);
        Assert.DoesNotContain("COM11", vm.AvailablePorts);
        Assert.Contains("COM12", vm.AvailablePorts);
        Assert.True(vm.IsValid);
        Assert.False(vm.HasValidationError);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task ValidateInputs_ShouldRejectDuplicatePairId()
    {
        var existing = new List<VirtualPortPair>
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
        var vm = new CreatePairViewModel(new FakeVSerialService(existing, new HashSet<string> { "COM10", "COM11" }, (2, "COM12", "COM13")));
        await vm.InitializeAsync();

        vm.PairId = 1;

        Assert.False(vm.IsValid);
        Assert.True(vm.HasValidationError);
        Assert.False(string.IsNullOrWhiteSpace(vm.ValidationError));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(256)]
    public void ValidateInputs_ShouldRejectOutOfRangePairId(int invalidId)
    {
        var vm = new CreatePairViewModel(new FakeVSerialService([], new HashSet<string>(), (1, "COM10", "COM11")))
        {
            PairId = invalidId,
            PortA = "COM10",
            PortB = "COM11"
        };

        Assert.False(vm.IsValid);
        Assert.True(vm.HasValidationError);
    }

    [Theory]
    [InlineData("COM0", "COM11")]
    [InlineData("COM257", "COM11")]
    [InlineData("INVALID", "COM11")]
    [InlineData("COM10", "COM10")]
    [InlineData("", "COM11")]
    public void ValidateInputs_ShouldRejectInvalidOrIdenticalPorts(string portA, string portB)
    {
        var vm = new CreatePairViewModel(new FakeVSerialService([], new HashSet<string>(), (1, "COM10", "COM11")))
        {
            PairId = 1,
            PortA = portA,
            PortB = portB
        };

        Assert.False(vm.IsValid);
        Assert.True(vm.HasValidationError);
    }

    [Fact]
    public async Task ValidateInputs_ShouldRejectOccupiedPort()
    {
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COM10" };
        var vm = new CreatePairViewModel(new FakeVSerialService([], occupied, (1, "COM12", "COM13")));
        await vm.InitializeAsync();

        vm.PortA = "COM10";

        Assert.False(vm.IsValid);
        Assert.True(vm.HasValidationError);
    }

    [Fact]
    public async Task MultiTopologyModes_ShouldResolveAndValidatePorts()
    {
        var vm = new CreatePairViewModel(new FakeVSerialService([], new HashSet<string>(), (1, "COM10", "COM11")));
        await vm.InitializeAsync();

        // Loopback 模式：仅需 1 个源端口
        vm.SelectedChannelType = VSerial.Core.Models.ChannelType.Loopback;
        vm.PortA = "COM30";
        Assert.True(vm.IsValid);
        var loopPorts = vm.GetResolvedPorts();
        Assert.Equal(new[] { "COM30" }, loopPorts.sources);
        Assert.Empty(loopPorts.targets);

        // Split 模式：1 源 -> 多目标
        vm.SelectedChannelType = VSerial.Core.Models.ChannelType.Split;
        vm.PortA = "COM40";
        vm.ExtraPortsText = "COM41, COM42";
        Assert.True(vm.IsValid);
        var splitPorts = vm.GetResolvedPorts();
        Assert.Equal(new[] { "COM40" }, splitPorts.sources);
        Assert.Equal(new[] { "COM41", "COM42" }, splitPorts.targets);

        // Split 重复端口校验
        vm.ExtraPortsText = "COM40, COM42";
        Assert.False(vm.IsValid);

        // Join 模式：多源 -> 1 目标
        vm.SelectedChannelType = VSerial.Core.Models.ChannelType.Join;
        vm.PortB = "COM52";
        vm.ExtraPortsText = "COM50, COM51";
        Assert.True(vm.IsValid);
        var joinPorts = vm.GetResolvedPorts();
        Assert.Equal(new[] { "COM50", "COM51" }, joinPorts.sources);
        Assert.Equal(new[] { "COM52" }, joinPorts.targets);

        // Bundle 模式：至少 2 个成员端口
        vm.SelectedChannelType = VSerial.Core.Models.ChannelType.Bundle;
        vm.ExtraPortsText = "COM60";
        Assert.False(vm.IsValid);
        vm.ExtraPortsText = "COM60, COM61, COM62";
        Assert.True(vm.IsValid);
    }

    [Fact]
    public async Task ExtraPortItems_AddAndRemove_ShouldSyncWithTextAndAvoidDuplicates()
    {
        var vm = new CreatePairViewModel(new FakeVSerialService([], new HashSet<string>(), (1, "COM10", "COM11")));
        await vm.InitializeAsync();

        vm.SelectedChannelType = VSerial.Core.Models.ChannelType.Split;
        Assert.Equal(2, vm.ExtraPortItems.Count);
        Assert.True(vm.CanRemoveExtraPort);
        Assert.True(vm.CanAddExtraPort);

        vm.AddExtraPortCommand.Execute(null);
        Assert.Equal(3, vm.ExtraPortItems.Count);
        // 新增端口不应与现有源端或目标端重复
        var allPorts = vm.ExtraPortItems.Select(x => x.PortName).Append(vm.PortA).ToList();
        Assert.Equal(allPorts.Count, allPorts.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(string.Join(", ", vm.ExtraPortItems.Select(x => x.PortName)), vm.ExtraPortsText);

        // 移除直到剩余 1 个目标端后不可继续移除
        vm.RemoveExtraPortCommand.Execute(vm.ExtraPortItems[0]);
        vm.RemoveExtraPortCommand.Execute(vm.ExtraPortItems[0]);
        Assert.Single(vm.ExtraPortItems);
        Assert.False(vm.CanRemoveExtraPort);
    }

    [Fact]
    public async Task SplitWithPhysicalPort_ShouldValidateAndResolvePhysicalBinding()
    {
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COM3" };
        var vm = new CreatePairViewModel(new FakeVSerialService([], occupied, (1, "COM10", "COM11")));
        await vm.InitializeAsync();

        vm.SelectedChannelType = VSerial.Core.Models.ChannelType.Split;
        vm.UsePhysicalPort = true;
        vm.SelectedPhysicalPort = "COM3";
        vm.ExtraPortsText = "COM10, COM11";

        // 虽然 COM3 在 occupied 集合里，但作为物理源端不应误报占用冲突
        Assert.True(vm.IsValid);
        Assert.Equal("COM3", vm.ResolvedPhysicalPort);
        var (sources, targets) = vm.GetResolvedPorts();
        Assert.Empty(sources);
        Assert.Equal(new[] { "COM10", "COM11" }, targets);

        // 若虚拟目标端与绑定的物理端口重名，则应拦截
        vm.ExtraPortsText = "COM3, COM11";
        Assert.False(vm.IsValid);
    }

    [Fact]
    public async Task JoinWithMultiplePhysicalPorts_ShouldValidateAndResolvePhysicalSources()
    {
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "COM3", "COM4" };
        var vm = new CreatePairViewModel(new FakeVSerialService([], occupied, (1, "COM10", "COM11")));
        await vm.InitializeAsync();

        vm.SelectedChannelType = VSerial.Core.Models.ChannelType.Join;
        vm.UsePhysicalPort = true;
        vm.ExtraPortsText = "COM3, COM4";
        vm.PortB = "COM10";

        // 多个物理源端即使在 occupied 中也允许，右侧目标虚拟口保持为 COM10
        Assert.True(vm.IsValid);
        Assert.Equal(new[] { "COM3", "COM4" }, vm.ResolvedPhysicalPorts);
        var (sources, targets) = vm.GetResolvedPorts();
        Assert.Empty(sources);
        Assert.Equal(new[] { "COM10" }, targets);

        // 右侧目标虚拟口若与物理源端重名则应拦截
        vm.PortB = "COM3";
        Assert.False(vm.IsValid);
    }

    [Fact]
    public async Task InitializeAsync_FiltersOutPhysicalPortsAlreadyUsedByExistingChannels()
    {
        var existing = new List<VirtualPortPair>
        {
            new()
            {
                PairId = 1,
                ChannelType = ChannelType.Join,
                Ports =
                {
                    new VirtualPortInfo { PairId = 1, PortName = "VSERIAL_BR_1_0", Role = PortRole.RoleA, PhysicalPortName = "COM8", IsStarted = true },
                    new VirtualPortInfo { PairId = 1, PortName = "VSERIAL_BR_1_1", Role = PortRole.RoleA, PhysicalPortName = "COM9", IsStarted = true },
                    new VirtualPortInfo { PairId = 1, PortName = "COM1", Role = PortRole.RoleB, IsStarted = true }
                }
            },
            new()
            {
                PairId = 2,
                ChannelType = ChannelType.Split,
                PhysicalPortName = "COM3",
                Ports =
                {
                    new VirtualPortInfo { PairId = 2, PortName = "VSERIAL_BR_2_0", Role = PortRole.RoleA, PhysicalPortName = "COM3", IsStarted = true },
                    new VirtualPortInfo { PairId = 2, PortName = "COM14", Role = PortRole.RoleB, IsStarted = true }
                }
            }
        };

        var physicalPorts = new[] { "COM3", "COM4", "COM8", "COM9", "COM12" };
        var vm = new CreatePairViewModel(new FakeVSerialService(existing, new HashSet<string>(), (3, "COM15", "COM16"), physicalPorts));

        await vm.InitializeAsync();

        Assert.Equal(new[] { "COM4", "COM12" }, vm.PhysicalPorts);
        Assert.Equal("COM4", vm.SelectedPhysicalPort);
        Assert.True(vm.HasDetectedPhysicalPorts);
    }

    [Fact]
    public async Task InitializeAsync_ClearsSelectedPhysicalPortWhenAllPhysicalPortsOccupied()
    {
        var existing = new List<VirtualPortPair>
        {
            new()
            {
                PairId = 1,
                ChannelType = ChannelType.Join,
                Ports =
                {
                    new VirtualPortInfo { PairId = 1, PortName = "VSERIAL_BR_1_0", Role = PortRole.RoleA, PhysicalPortName = "COM8", IsStarted = true },
                    new VirtualPortInfo { PairId = 1, PortName = "VSERIAL_BR_1_1", Role = PortRole.RoleA, PhysicalPortName = "COM9", IsStarted = true },
                    new VirtualPortInfo { PairId = 1, PortName = "COM1", Role = PortRole.RoleB, IsStarted = true }
                }
            }
        };

        var physicalPorts = new[] { "COM8", "COM9" };
        var vm = new CreatePairViewModel(new FakeVSerialService(existing, new HashSet<string>(), (2, "COM12", "COM13"), physicalPorts))
        {
            SelectedPhysicalPort = "COM8"
        };

        await vm.InitializeAsync();

        Assert.Empty(vm.PhysicalPorts);
        Assert.False(vm.HasDetectedPhysicalPorts);
        Assert.Equal(string.Empty, vm.SelectedPhysicalPort);
    }

    /// <summary>
    /// 用于 CreatePairViewModel 测试的内存级虚拟串口服务替身
    /// </summary>
    private sealed class FakeVSerialService : IVSerialService
    {
        private readonly List<VirtualPortPair> _pairs;
        private readonly ISet<string> _occupiedPorts;
        private readonly (int nextPairId, string suggestedPortA, string suggestedPortB) _suggestion;
        private readonly IReadOnlyList<string> _physicalPorts;

        public FakeVSerialService(
            List<VirtualPortPair> pairs,
            ISet<string> occupiedPorts,
            (int nextPairId, string suggestedPortA, string suggestedPortB) suggestion,
            IReadOnlyList<string>? physicalPorts = null)
        {
            _pairs = pairs;
            _occupiedPorts = occupiedPorts;
            _suggestion = suggestion;
            _physicalPorts = physicalPorts ?? new[] { "COM3" };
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
            => Task.FromResult(_physicalPorts);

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
            => Task.FromResult(_suggestion);

        public Task<ISet<string>> GetOccupiedPortsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_occupiedPorts);
    }
}
