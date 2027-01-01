using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Logging;

namespace VSerial.Core.Services.BridgeIpc;

/// <summary>
/// 桥接服务智能代理：优先通过 Named Pipe 委托给 VSerialBridge 后台服务（关闭 GUI 不中断）；
/// 若后台服务未安装或未启动（如绿色便携版），自动平滑降级为进程内桥接。
/// </summary>
public sealed class RemoteOrLocalBridgeService : IHardwarePortBridgeService
{
    private readonly BridgeIpcClient _ipcClient;
    private readonly IHardwarePortBridgeService _localBridge;
    private readonly IVSerialLogger _logger;
    private readonly ConcurrentDictionary<int, bool> _remoteRunning = new();
    private readonly ConcurrentDictionary<int, string?> _remoteErrors = new();
    private bool _disposed;

    /// <summary>
    /// 当前是否已连接至后台 VSerialBridge 服务
    /// </summary>
    public bool IsUsingRemoteService { get; private set; }

    public event Action<int, bool, string?>? BridgeStateChanged;

    public RemoteOrLocalBridgeService(
        IPortMonitorService? monitorService = null,
        IVSerialLogger? logger = null,
        BridgeIpcClient? ipcClient = null,
        IHardwarePortBridgeService? localBridge = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _ipcClient = ipcClient ?? new BridgeIpcClient();
        _localBridge = localBridge ?? new HardwarePortBridgeService(monitorService, logger);
        _localBridge.BridgeStateChanged += OnLocalBridgeStateChanged;
    }

    private void OnLocalBridgeStateChanged(int channelId, bool isRunning, string? error)
    {
        if (!IsUsingRemoteService)
        {
            BridgeStateChanged?.Invoke(channelId, isRunning, error);
        }
    }

    /// <summary>
    /// 探测并同步后台服务的桥接运行状态
    /// </summary>
    public async Task SyncRemoteStatusAsync(CancellationToken ct = default)
    {
        try
        {
            var resp = await _ipcClient.GetStatusAsync(ct).ConfigureAwait(false);
            if (resp.Success)
            {
                IsUsingRemoteService = true;
                ApplyRemoteSnapshot(resp);
                return;
            }
        }
        catch
        {
            // 后台服务未运行或未安装，平滑降级到本地模式
        }

        IsUsingRemoteService = false;
    }

    /// <inheritdoc />
    public Task StartBridgeAsync(
        int channelId,
        string physicalPort,
        string virtualBridgePort,
        IReadOnlyList<string> peerVirtualPorts,
        CancellationToken cancellationToken = default)
    {
        return StartBridgesAsync(
            channelId,
            new[] { (physicalPort, virtualBridgePort) },
            peerVirtualPorts,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task StartBridgesAsync(
        int channelId,
        IReadOnlyList<(string PhysicalPort, string VirtualBridgePort)> bindings,
        IReadOnlyList<string> peerVirtualPorts,
        CancellationToken cancellationToken = default)
    {
        if (await _ipcClient.PingAsync(cancellationToken).ConfigureAwait(false))
        {
            IsUsingRemoteService = true;
            var resp = await _ipcClient.StartBridgeAsync(channelId, bindings, peerVirtualPorts, cancellationToken).ConfigureAwait(false);
            if (!resp.Success)
            {
                string err = resp.Error ?? "后台桥接服务启动失败。";
                _remoteRunning[channelId] = false;
                _remoteErrors[channelId] = err;
                BridgeStateChanged?.Invoke(channelId, false, err);
                throw new IOException(err);
            }

            ApplyRemoteSnapshot(resp);
            BridgeStateChanged?.Invoke(channelId, true, null);
            return;
        }

        IsUsingRemoteService = false;
        _logger.Debug("未检测到 VSerialBridge 后台服务，降级为进程内桥接。");
        await _localBridge.StartBridgesAsync(channelId, bindings, peerVirtualPorts, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task StopBridgeAsync(int channelId)
    {
        if (IsUsingRemoteService && await _ipcClient.PingAsync().ConfigureAwait(false))
        {
            var resp = await _ipcClient.StopBridgeAsync(channelId).ConfigureAwait(false);
            ApplyRemoteSnapshot(resp);
            BridgeStateChanged?.Invoke(channelId, false, resp.ChannelErrors.GetValueOrDefault(channelId));
            return;
        }

        IsUsingRemoteService = false;
        await _localBridge.StopBridgeAsync(channelId).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task StopAllAsync()
    {
        // 若由后台服务托管，关闭 GUI 时保留后台物理桥接持续运行
        if (IsUsingRemoteService)
        {
            return;
        }

        await _localBridge.StopAllAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public bool IsBridgeRunning(int channelId)
    {
        if (IsUsingRemoteService)
        {
            return _remoteRunning.GetValueOrDefault(channelId);
        }
        return _localBridge.IsBridgeRunning(channelId);
    }

    /// <inheritdoc />
    public string? GetBridgeError(int channelId)
    {
        if (IsUsingRemoteService)
        {
            return _remoteErrors.GetValueOrDefault(channelId);
        }
        return _localBridge.GetBridgeError(channelId);
    }

    private void ApplyRemoteSnapshot(BridgeIpcResponse resp)
    {
        var runningSet = resp.RunningChannels.ToHashSet();
        var knownKeys = _remoteRunning.Keys.Union(runningSet).Union(resp.ChannelErrors.Keys).ToList();

        foreach (var chId in knownKeys)
        {
            bool running = runningSet.Contains(chId);
            _remoteRunning[chId] = running;
            _remoteErrors[chId] = resp.ChannelErrors.GetValueOrDefault(chId);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _localBridge.BridgeStateChanged -= OnLocalBridgeStateChanged;
        // 仅释放本地进程内桥接；后台服务托管的会话保持运行
        _localBridge.Dispose();
    }
}
