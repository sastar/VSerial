using System;
using System.Collections.Generic;

namespace VSerial.Core.Models;

/// <summary>
/// 虚拟串口配置方案 JSON 导入/导出模型
/// </summary>
public class PortPairProfile
{
    public string Version { get; set; } = "2.3.1";
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    public List<PortPairProfileEntry> Pairs { get; set; } = new();
}

/// <summary>
/// 单条虚拟串口通道配置项（兼容旧版 Pair 仅包含 PortA/PortB 的格式）
/// </summary>
public class PortPairProfileEntry
{
    public int PairId { get; set; }
    public ChannelType ChannelType { get; set; } = ChannelType.Pair;
    public string PortA { get; set; } = string.Empty;
    public string PortB { get; set; } = string.Empty;
    public List<string>? SourcePorts { get; set; }
    public List<string>? TargetPorts { get; set; }
    public string? PhysicalPortName { get; set; }
    public List<string>? PhysicalPorts { get; set; }
    public bool EmulateBaudRate { get; set; }
}
