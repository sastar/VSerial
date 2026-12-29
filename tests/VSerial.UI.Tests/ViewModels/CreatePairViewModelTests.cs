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

    /// <summary>
    /// 用于 CreatePairViewModel 测试的内存级虚拟串口服务替身
    /// </summary>
    private sealed class FakeVSerialService : IVSerialService
    {
        private readonly List<VirtualPortPair> _pairs;
        private readonly ISet<string> _occupiedPorts;
        private readonly (int nextPairId, string suggestedPortA, string suggestedPortB) _suggestion;

        public FakeVSerialService(
            List<VirtualPortPair> pairs,
            ISet<string> occupiedPorts,
            (int nextPairId, string suggestedPortA, string suggestedPortB) suggestion)
        {
            _pairs = pairs;
            _occupiedPorts = occupiedPorts;
            _suggestion = suggestion;
        }

        public Task<IReadOnlyList<VirtualPortPair>> GetPairsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VirtualPortPair>>(_pairs);

        public Task<VirtualPortPair?> GetPairByIdAsync(int pairId, CancellationToken cancellationToken = default)
            => Task.FromResult(_pairs.FirstOrDefault(p => p.PairId == pairId));

        public Task<VirtualPortPair> CreatePairAsync(int pairId, string portA, string portB, CancellationToken cancellationToken = default)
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
