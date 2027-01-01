using System.Collections.Generic;

namespace VSerial.Core.Services.BridgeIpc;

/// <summary>
/// 物理串口后台桥接服务 IPC 控制协议定义（基于本机 Named Pipe + 单行 JSON）
/// </summary>
public static class BridgeIpcProtocol
{
    /// <summary>
    /// 默认控制管道名称
    /// </summary>
    public const string PipeName = "VSerialBridgeControl";

    public const string ActionPing = "ping";
    public const string ActionStatus = "status";
    public const string ActionStart = "start";
    public const string ActionStop = "stop";
    public const string ActionStopAll = "stop_all";
    public const string ActionReload = "reload";
}

/// <summary>
/// 单组物理口与内部虚拟桥接端口映射 DTO
/// </summary>
public sealed class BridgeBindingDto
{
    public string PhysicalPort { get; set; } = string.Empty;
    public string VirtualBridgePort { get; set; } = string.Empty;
}

/// <summary>
/// IPC 请求消息体
/// </summary>
public sealed class BridgeIpcRequest
{
    public string Action { get; set; } = string.Empty;
    public int ChannelId { get; set; }
    public List<BridgeBindingDto>? Bindings { get; set; }
    public List<string>? PeerVirtualPorts { get; set; }
}

/// <summary>
/// IPC 响应消息体
/// </summary>
public sealed class BridgeIpcResponse
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public List<int> RunningChannels { get; set; } = new();
    public Dictionary<int, string?> ChannelErrors { get; set; } = new();

    public static BridgeIpcResponse Ok(
        IEnumerable<int>? runningChannels = null,
        Dictionary<int, string?>? channelErrors = null)
    {
        return new BridgeIpcResponse
        {
            Success = true,
            RunningChannels = runningChannels != null ? new List<int>(runningChannels) : new List<int>(),
            ChannelErrors = channelErrors != null ? new Dictionary<int, string?>(channelErrors) : new Dictionary<int, string?>()
        };
    }

    public static BridgeIpcResponse Fail(string error)
    {
        return new BridgeIpcResponse
        {
            Success = false,
            Error = error
        };
    }
}
