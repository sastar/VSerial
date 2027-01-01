using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VSerial.Core.Services;

/// <summary>
/// 物理硬件串口与虚拟通道之间的用户态异步桥接服务接口
/// </summary>
public interface IHardwarePortBridgeService : IDisposable
{
    /// <summary>
    /// 桥接运行状态变更事件：(channelId, isRunning, errorMessage)
    /// </summary>
    event Action<int, bool, string?>? BridgeStateChanged;

    /// <summary>
    /// 启动指定通道的单对双向异步桥接会话
    /// </summary>
    Task StartBridgeAsync(
        int channelId,
        string physicalPort,
        string virtualBridgePort,
        IReadOnlyList<string> peerVirtualPorts,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 启动指定通道的多物理端口并发桥接会话（用于 Join 多物理口汇聚至单虚拟口）
    /// </summary>
    Task StartBridgesAsync(
        int channelId,
        IReadOnlyList<(string PhysicalPort, string VirtualBridgePort)> bindings,
        IReadOnlyList<string> peerVirtualPorts,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 停止指定通道的桥接会话并释放物理串口句柄
    /// </summary>
    Task StopBridgeAsync(int channelId);

    /// <summary>
    /// 停止所有正在运行的桥接会话
    /// </summary>
    Task StopAllAsync();

    /// <summary>
    /// 查询指定通道的桥接会话是否正在运行
    /// </summary>
    bool IsBridgeRunning(int channelId);

    /// <summary>
    /// 获取指定通道最近一次桥接错误信息（若无则返回 null）
    /// </summary>
    string? GetBridgeError(int channelId);
}
