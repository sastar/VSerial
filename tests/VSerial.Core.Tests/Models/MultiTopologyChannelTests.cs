using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using VSerial.Core.Exceptions;
using VSerial.Core.Models;
using VSerial.Core.Services;
using Xunit;

namespace VSerial.Core.Tests.Models;

/// <summary>
/// 多拓扑虚拟通道模型（Loopback / Split / Join / Bundle）与参数校验单元测试
/// </summary>
public class MultiTopologyChannelTests
{
    private static VirtualPortInfo MakePort(string name, int id, PortRole role, ChannelType type, bool started = true, uint problem = 0)
    {
        return new VirtualPortInfo
        {
            PortName = name,
            PairId = id,
            Role = role,
            ChannelType = type,
            IsStarted = started,
            ProblemCode = problem
        };
    }

    [Fact]
    public void LoopbackChannel_ShouldReportNormalAndDisplayName()
    {
        var ch = new VirtualPortPair
        {
            PairId = 10,
            ChannelType = ChannelType.Loopback,
            Ports = new List<VirtualPortInfo>
            {
                MakePort("COM30", 10, PortRole.RoleA, ChannelType.Loopback)
            }
        };

        Assert.Equal(PairStatus.Normal, ch.Status);
        Assert.Equal("COM30 (Loopback)", ch.DisplayName);
        Assert.Single(ch.SourcePorts);
        Assert.Empty(ch.TargetPorts);
    }

    [Fact]
    public void SplitChannel_ShouldFormatOneToManyAndDetectStates()
    {
        var ch = new VirtualPortPair
        {
            PairId = 11,
            ChannelType = ChannelType.Split,
            Ports = new List<VirtualPortInfo>
            {
                MakePort("COM40", 11, PortRole.RoleA, ChannelType.Split),
                MakePort("COM41", 11, PortRole.RoleB, ChannelType.Split),
                MakePort("COM42", 11, PortRole.RoleB, ChannelType.Split)
            }
        };

        Assert.Equal(PairStatus.Normal, ch.Status);
        Assert.Equal("COM40 -> COM41, COM42", ch.DisplayName);
        Assert.Single(ch.SourcePorts);
        Assert.Equal(2, ch.TargetPorts.Count);

        // 一个副端主动禁用且其余正常 -> Disabled
        ch.Ports[2].IsStarted = false;
        ch.Ports[2].ProblemCode = VirtualPortInfo.ProblemCodeDisabled;
        Assert.Equal(PairStatus.Disabled, ch.Status);

        // 一个副端真实故障 (Code 10) -> DeviceProblem
        ch.Ports[1].IsStarted = false;
        ch.Ports[1].ProblemCode = 10;
        Assert.Equal(PairStatus.DeviceProblem, ch.Status);
    }

    [Fact]
    public void JoinChannel_ShouldFormatManyToOneAndRequireBothSides()
    {
        var ch = new VirtualPortPair
        {
            PairId = 12,
            ChannelType = ChannelType.Join,
            Ports = new List<VirtualPortInfo>
            {
                MakePort("COM50", 12, PortRole.RoleA, ChannelType.Join),
                MakePort("COM51", 12, PortRole.RoleA, ChannelType.Join)
            }
        };

        Assert.Equal(PairStatus.Incomplete, ch.Status);

        ch.Ports.Add(MakePort("COM52", 12, PortRole.RoleB, ChannelType.Join));
        Assert.Equal(PairStatus.Normal, ch.Status);
        Assert.Equal("COM50, COM51 -> COM52", ch.DisplayName);
    }

    [Fact]
    public void BundleChannel_ShouldRequireAtLeastTwoPorts()
    {
        var ch = new VirtualPortPair
        {
            PairId = 13,
            ChannelType = ChannelType.Bundle,
            Ports = new List<VirtualPortInfo>
            {
                MakePort("COM60", 13, PortRole.RoleA, ChannelType.Bundle)
            }
        };

        Assert.Equal(PairStatus.Incomplete, ch.Status);

        ch.Ports.Add(MakePort("COM61", 13, PortRole.RoleA, ChannelType.Bundle));
        ch.Ports.Add(MakePort("COM62", 13, PortRole.RoleB, ChannelType.Bundle));
        Assert.Equal(PairStatus.Normal, ch.Status);
        Assert.Equal("COM60 <-> COM61 <-> COM62", ch.DisplayName);
    }

    [Fact]
    public void ProfileEntry_ShouldRoundTripMultiTopologyAndRemainBackwardCompatible()
    {
        var profile = new PortPairProfile
        {
            Version = "2.2.0",
            Pairs = new List<PortPairProfileEntry>
            {
                new()
                {
                    PairId = 1,
                    ChannelType = ChannelType.Split,
                    SourcePorts = new List<string> { "COM40" },
                    TargetPorts = new List<string> { "COM41", "COM42" },
                    EmulateBaudRate = true
                }
            }
        };

        string json = JsonSerializer.Serialize(profile);
        var deserialized = JsonSerializer.Deserialize<PortPairProfile>(json);

        Assert.NotNull(deserialized);
        Assert.Single(deserialized!.Pairs);
        Assert.Equal(ChannelType.Split, deserialized.Pairs[0].ChannelType);
        Assert.Equal(new[] { "COM41", "COM42" }, deserialized.Pairs[0].TargetPorts);
        Assert.True(deserialized.Pairs[0].EmulateBaudRate);

        // 旧版不含 ChannelType / SourcePorts / TargetPorts 的 JSON
        const string legacyJson = """{"Version":"2.2.0","Pairs":[{"PairId":2,"PortA":"COM10","PortB":"COM11","EmulateBaudRate":false}]}""";
        var legacy = JsonSerializer.Deserialize<PortPairProfile>(legacyJson);
        Assert.NotNull(legacy);
        Assert.Equal(ChannelType.Pair, legacy!.Pairs[0].ChannelType);
        Assert.Equal("COM10", legacy.Pairs[0].PortA);
        Assert.Equal("COM11", legacy.Pairs[0].PortB);
    }

    [Fact]
    public async Task CreateChannelAsync_ShouldValidateArguments()
    {
        var svc = new VSerialService();

        await Assert.ThrowsAsync<VSerialException>(() =>
            svc.CreateChannelAsync(0, ChannelType.Loopback, new[] { "COM10" }, new string[0]));

        await Assert.ThrowsAsync<VSerialException>(() =>
            svc.CreateChannelAsync(1, ChannelType.Loopback, new[] { "COM10" }, new[] { "COM11" }));

        await Assert.ThrowsAsync<VSerialException>(() =>
            svc.CreateChannelAsync(1, ChannelType.Split, new[] { "COM10" }, new string[0]));

        await Assert.ThrowsAsync<VSerialException>(() =>
            svc.CreateChannelAsync(1, ChannelType.Bundle, new[] { "COM10" }, new string[0]));

        await Assert.ThrowsAsync<VSerialException>(() =>
            svc.CreateChannelAsync(1, ChannelType.Split, new[] { "COM10" }, new[] { "COM10", "COM11" }));

        await Assert.ThrowsAsync<VSerialException>(() =>
            svc.CreateChannelAsync(1, ChannelType.Split, new[] { "BAD" }, new[] { "COM11" }));
    }

    [Fact]
    public void JoinWithMultiplePhysicalPorts_ShouldExposeBindingsAndHideInternalPortNames()
    {
        var ch = new VirtualPortPair
        {
            PairId = 20,
            ChannelType = ChannelType.Join,
            Ports = new List<VirtualPortInfo>
            {
                new() { PairId = 20, PortName = "COM250", Role = PortRole.RoleA, ChannelType = ChannelType.Join, IsStarted = true, PhysicalPortName = "COM3" },
                new() { PairId = 20, PortName = "COM249", Role = PortRole.RoleA, ChannelType = ChannelType.Join, IsStarted = true, PhysicalPortName = "COM4" },
                new() { PairId = 20, PortName = "COM10", Role = PortRole.RoleB, ChannelType = ChannelType.Join, IsStarted = true }
            }
        };

        Assert.True(ch.HasPhysicalPort);
        Assert.Equal(2, ch.BridgeBindings.Count);
        Assert.Equal("[HW] COM3, [HW] COM4 -> COM10", ch.DisplayName);
        Assert.Equal("COM3", ch.SourcePorts[0].TopologyDisplayName);
        Assert.Equal("COM4", ch.SourcePorts[1].TopologyDisplayName);
        Assert.Equal("COM10", ch.TargetPorts[0].TopologyDisplayName);
    }

    [Fact]
    public void BuildDeviceFriendlyName_ShouldDescribeTopologyClearly()
    {
        Assert.Equal(
            "VSerial Join [COM8+COM9] (COM11)",
            VSerialService.BuildDeviceFriendlyName("COM11", ChannelType.Join, new string[0], new[] { "COM11" }, new[] { "COM8", "COM9" }));

        Assert.Equal(
            "VSerial Split [COM8] (COM11)",
            VSerialService.BuildDeviceFriendlyName("COM11", ChannelType.Split, new string[0], new[] { "COM11", "COM12" }, new[] { "COM8" }));

        Assert.Equal(
            "VSerial Loopback (COM30)",
            VSerialService.BuildDeviceFriendlyName("COM30", ChannelType.Loopback, new[] { "COM30" }, new string[0]));

        Assert.Equal(
            "VSerial Bundle [COM10+COM11+COM16] (COM10)",
            VSerialService.BuildDeviceFriendlyName("COM10", ChannelType.Bundle, new[] { "COM10", "COM11", "COM16" }, new string[0]));

        Assert.Equal(
            "VSerial Pair [COM10<->COM11] (COM10)",
            VSerialService.BuildDeviceFriendlyName("COM10", ChannelType.Pair, new[] { "COM10" }, new[] { "COM11" }));

        Assert.Equal(
            "VSerial Internal Bridge [COM8] (COM249)",
            VSerialService.BuildDeviceFriendlyName("COM249", ChannelType.Join, new string[0], new[] { "COM11" }, new[] { "COM8", "COM9" }, "COM8"));

        // SPDRP_DEVICEDESC（供 VOFA+ / Qt QSerialPortInfo::description() 读取）
        Assert.Equal(
            "VSerial Join [COM8+COM9]",
            VSerialService.BuildDeviceDescription("COM11", ChannelType.Join, new string[0], new[] { "COM11" }, new[] { "COM8", "COM9" }));

        Assert.Equal(
            "VSerial Split [COM8]",
            VSerialService.BuildDeviceDescription("COM11", ChannelType.Split, new string[0], new[] { "COM11", "COM12" }, new[] { "COM8" }));

        Assert.Equal(
            "VSerial Pair [COM10<->COM11]",
            VSerialService.BuildDeviceDescription("COM10", ChannelType.Pair, new[] { "COM10" }, new[] { "COM11" }));
    }

    [Fact]
    public void IsOrphanPdoSerialCommEntry_ShouldMatchOnlyMissingHexPdoNames()
    {
        var live = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase)
        {
            @"\Device\00000fcb",
            @"\Device\00000FCC"
        };

        // 孤儿 8 位十六进制 PDO -> 应判定清理
        Assert.True(VSerialService.IsOrphanPdoSerialCommEntry(@"\Device\00000f7e", live));

        // 仍存活的 PDO（忽略大小写）-> 不清理
        Assert.False(VSerialService.IsOrphanPdoSerialCommEntry(@"\Device\00000FCB", live));
        Assert.False(VSerialService.IsOrphanPdoSerialCommEntry(@"\Device\00000fcc", live));

        // 物理串口 / 系统串口 / 非标准名称 -> 绝对不清理
        Assert.False(VSerialService.IsOrphanPdoSerialCommEntry(@"\Device\USBSER000", live));
        Assert.False(VSerialService.IsOrphanPdoSerialCommEntry(@"\Device\BthModem0", live));
        Assert.False(VSerialService.IsOrphanPdoSerialCommEntry(@"\Device\VCP0", live));
        Assert.False(VSerialService.IsOrphanPdoSerialCommEntry(@"\Device\Serial0", live));
        Assert.False(VSerialService.IsOrphanPdoSerialCommEntry(@"\Device\00000f7", live));
        Assert.False(VSerialService.IsOrphanPdoSerialCommEntry(string.Empty, live));
    }
}
