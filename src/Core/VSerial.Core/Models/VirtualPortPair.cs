using System.Collections.Generic;
using System.Linq;

namespace VSerial.Core.Models;

/// <summary>
/// 通用虚拟串口通道模型（兼容 Pair 1↔1、Loopback 自环、Split 1→N、Join N→1、Bundle N↔N）
/// </summary>
public class VirtualPortPair
{
    /// <summary>
    /// 通道唯一标识 ID（沿用 PairId 属性名以兼容旧版界面与调用方）
    /// </summary>
    public int PairId { get; set; }

    /// <summary>
    /// 通道拓扑类型
    /// </summary>
    public ChannelType ChannelType { get; set; } = ChannelType.Pair;

    /// <summary>
    /// 通道内全部成员端口集合（多拓扑枚举时填充；旧版单测仅设置 PortA/PortB 时自动回退）
    /// </summary>
    public List<VirtualPortInfo> Ports { get; set; } = new();

    /// <summary>
    /// 绑定的物理硬件串口名称（仅 Split/Join 物理桥接模式下非空，如 COM3）
    /// </summary>
    public string? PhysicalPortName { get; set; }

    /// <summary>
    /// 通道内全部物理串口与内部虚拟桥接端口的映射集合（支持 Split 单物理口与 Join 多物理口）
    /// </summary>
    public IReadOnlyList<(string VirtualPort, string PhysicalPort)> BridgeBindings
    {
        get
        {
            var bindings = new List<(string VirtualPort, string PhysicalPort)>();
            foreach (var p in AllPorts)
            {
                if (p.IsPhysicalBridge && !string.IsNullOrWhiteSpace(p.PortName))
                {
                    bindings.Add((p.PortName, p.PhysicalPortName!));
                }
            }

            // 兼容旧测试仅设置通道级 PhysicalPortName 的情况
            if (bindings.Count == 0 && !string.IsNullOrWhiteSpace(PhysicalPortName))
            {
                string? fallbackVirt = ChannelType switch
                {
                    ChannelType.Split => SourcePorts.FirstOrDefault()?.PortName,
                    ChannelType.Join => TargetPorts.FirstOrDefault()?.PortName,
                    _ => null
                };
                if (!string.IsNullOrWhiteSpace(fallbackVirt))
                {
                    bindings.Add((fallbackVirt, PhysicalPortName!));
                }
            }

            return bindings;
        }
    }

    /// <summary>
    /// 当前通道是否绑定了物理硬件串口桥接
    /// </summary>
    public bool HasPhysicalPort => BridgeBindings.Count > 0 || !string.IsNullOrWhiteSpace(PhysicalPortName);

    /// <summary>
    /// 与物理串口对接的内部虚拟桥接端口名（Split 取源端，Join 取目标端）
    /// </summary>
    public string? BridgeVirtualPortName => ChannelType switch
    {
        ChannelType.Split => SourcePorts.FirstOrDefault()?.PortName,
        ChannelType.Join => TargetPorts.FirstOrDefault()?.PortName,
        _ => null
    };

    /// <summary>
    /// 配对中的 A 端串口信息 (Role 0)
    /// </summary>
    public VirtualPortInfo PortA { get; set; } = new();

    /// <summary>
    /// 配对中的 B 端串口信息 (Role 1)
    /// </summary>
    public VirtualPortInfo PortB { get; set; } = new();

    /// <summary>
    /// 是否存在 A 端设备节点
    /// </summary>
    public bool HasPortA { get; set; }

    /// <summary>
    /// 是否存在 B 端设备节点
    /// </summary>
    public bool HasPortB { get; set; }

    /// <summary>
    /// 全部有效成员端口快照（优先使用 Ports 集合，否则回退到 HasPortA/HasPortB）
    /// </summary>
    public IReadOnlyList<VirtualPortInfo> AllPorts
    {
        get
        {
            if (Ports.Count > 0)
            {
                return Ports;
            }

            var list = new List<VirtualPortInfo>(2);
            if (HasPortA) list.Add(PortA);
            if (HasPortB) list.Add(PortB);
            return list;
        }
    }

    /// <summary>
    /// 源端 / 主端成员端口集合（RoleA）
    /// </summary>
    public IReadOnlyList<VirtualPortInfo> SourcePorts
    {
        get
        {
            if (Ports.Count > 0)
            {
                return Ports.Where(p => p.Role == PortRole.RoleA).ToList();
            }

            return HasPortA ? new[] { PortA } : System.Array.Empty<VirtualPortInfo>();
        }
    }

    /// <summary>
    /// 目标端 / 副端成员端口集合（RoleB）
    /// </summary>
    public IReadOnlyList<VirtualPortInfo> TargetPorts
    {
        get
        {
            if (Ports.Count > 0)
            {
                return Ports.Where(p => p.Role == PortRole.RoleB).ToList();
            }

            return HasPortB ? new[] { PortB } : System.Array.Empty<VirtualPortInfo>();
        }
    }

    /// <summary>
    /// 通道综合运行状态
    /// </summary>
    public PairStatus Status
    {
        get
        {
            var members = AllPorts;
            bool isComplete = ChannelType switch
            {
                ChannelType.Loopback => members.Count >= 1,
                ChannelType.Split => SourcePorts.Count >= 1 && TargetPorts.Count >= 1,
                ChannelType.Join => SourcePorts.Count >= 1 && TargetPorts.Count >= 1,
                ChannelType.Bundle => members.Count >= 2,
                _ => HasPortA && HasPortB
            };

            if (!isComplete)
            {
                return PairStatus.Incomplete;
            }

            bool allOk = members.All(p => p.IsStarted && p.ProblemCode == 0);
            if (allOk)
            {
                return PairStatus.Normal;
            }

            // 存在主动禁用节点且其余节点无真实故障码时，判定为已禁用而非端口故障
            bool hasDisabled = members.Any(p => p.IsDisabled);
            bool allOkOrDisabled = members.All(p => p.IsDisabled || (p.IsStarted && p.ProblemCode == 0));
            if (hasDisabled && allOkOrDisabled)
            {
                return PairStatus.Disabled;
            }

            return PairStatus.DeviceProblem;
        }
    }

    /// <summary>
    /// 通道可读显示文本（例如 "COM10 &lt;-&gt; COM11"、"COM10 -> COM11, COM12"）
    /// </summary>
    public string DisplayName
    {
        get
        {
            switch (ChannelType)
            {
                case ChannelType.Loopback:
                {
                    var p = AllPorts.FirstOrDefault();
                    string name = p != null ? p.PortName : "[未分配]";
                    return $"{name} (Loopback)";
                }
                case ChannelType.Split:
                {
                    string src;
                    if (SourcePorts.Count > 0 && SourcePorts[0].IsPhysicalBridge)
                    {
                        src = $"[HW] {SourcePorts[0].PhysicalPortName}";
                    }
                    else if (HasPhysicalPort && !string.IsNullOrWhiteSpace(PhysicalPortName))
                    {
                        src = $"[HW] {PhysicalPortName}";
                    }
                    else
                    {
                        src = SourcePorts.Count > 0 ? SourcePorts[0].PortName : "[未分配]";
                    }

                    string dst = TargetPorts.Count > 0
                        ? string.Join(", ", TargetPorts.Select(p => p.IsPhysicalBridge ? $"[HW] {p.PhysicalPortName}" : p.PortName))
                        : "[未分配]";
                    return $"{src} -> {dst}";
                }
                case ChannelType.Join:
                {
                    string src = SourcePorts.Count > 0
                        ? string.Join(", ", SourcePorts.Select(p => p.IsPhysicalBridge ? $"[HW] {p.PhysicalPortName}" : p.PortName))
                        : "[未分配]";

                    string dst;
                    if (TargetPorts.Count > 0 && TargetPorts[0].IsPhysicalBridge)
                    {
                        dst = $"[HW] {TargetPorts[0].PhysicalPortName}";
                    }
                    else if (HasPhysicalPort && !string.IsNullOrWhiteSpace(PhysicalPortName) && !SourcePorts.Any(p => p.IsPhysicalBridge))
                    {
                        dst = $"[HW] {PhysicalPortName}";
                    }
                    else
                    {
                        dst = TargetPorts.Count > 0 ? TargetPorts[0].PortName : "[未分配]";
                    }
                    return $"{src} -> {dst}";
                }
                case ChannelType.Bundle:
                {
                    var members = AllPorts;
                    return members.Count > 0
                        ? string.Join(" <-> ", members.Select(p => p.PortName))
                        : "[未分配]";
                }
                case ChannelType.Pair:
                default:
                {
                    string a = HasPortA ? PortA.PortName : "[未分配]";
                    string b = HasPortB ? PortB.PortName : "[未分配]";
                    return $"{a} <-> {b}";
                }
            }
        }
    }

    /// <summary>
    /// 状态的中文详细描述
    /// </summary>
    public string StatusDescription
    {
        get
        {
            return Status switch
            {
                PairStatus.Normal => "正常互联 (Started OK)",
                PairStatus.Disabled => "已禁用 (Disabled)",
                PairStatus.DeviceProblem => ChannelType == ChannelType.Pair
                    ? $"端口异常: A端[{PortA.StatusDescription}], B端[{PortB.StatusDescription}]"
                    : $"端口异常: {string.Join(", ", AllPorts.Select(p => $"{p.PortName}[{p.StatusDescription}]"))}",
                PairStatus.Incomplete => ChannelType == ChannelType.Pair
                    ? (HasPortA ? "配对缺失 B 端端口" : "配对缺失 A 端端口")
                    : $"通道成员不完整 ({ChannelType})",
                _ => "未知状态"
            };
        }
    }

    public override string ToString()
    {
        return $"[Pair {PairId}] {DisplayName} - {StatusDescription}";
    }
}
