using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VSerial.Core.Services.BridgeIpc;

/// <summary>
/// 后台物理串口桥接服务 Named Pipe IPC 客户端
/// </summary>
public sealed class BridgeIpcClient
{
    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public BridgeIpcClient(string pipeName = BridgeIpcProtocol.PipeName, int connectTimeoutMs = 400)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? BridgeIpcProtocol.PipeName : pipeName;
        _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : 400;
    }

    /// <summary>
    /// 探测后台桥接服务是否在线
    /// </summary>
    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            var resp = await SendAsync(new BridgeIpcRequest { Action = BridgeIpcProtocol.ActionPing }, ct).ConfigureAwait(false);
            return resp.Success;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 查询后台服务当前运行中的桥接通道及错误信息
    /// </summary>
    public Task<BridgeIpcResponse> GetStatusAsync(CancellationToken ct = default)
    {
        return SendAsync(new BridgeIpcRequest { Action = BridgeIpcProtocol.ActionStatus }, ct);
    }

    /// <summary>
    /// 请求后台服务启动指定通道的物理串口桥接
    /// </summary>
    public Task<BridgeIpcResponse> StartBridgeAsync(
        int channelId,
        IReadOnlyList<(string PhysicalPort, string VirtualBridgePort)> bindings,
        IReadOnlyList<string> peerVirtualPorts,
        CancellationToken ct = default)
    {
        var req = new BridgeIpcRequest
        {
            Action = BridgeIpcProtocol.ActionStart,
            ChannelId = channelId,
            Bindings = bindings.Select(b => new BridgeBindingDto
            {
                PhysicalPort = b.PhysicalPort,
                VirtualBridgePort = b.VirtualBridgePort
            }).ToList(),
            PeerVirtualPorts = peerVirtualPorts.ToList()
        };
        return SendAsync(req, ct);
    }

    /// <summary>
    /// 请求后台服务停止指定通道的物理串口桥接
    /// </summary>
    public Task<BridgeIpcResponse> StopBridgeAsync(int channelId, CancellationToken ct = default)
    {
        return SendAsync(new BridgeIpcRequest
        {
            Action = BridgeIpcProtocol.ActionStop,
            ChannelId = channelId
        }, ct);
    }

    /// <summary>
    /// 请求后台服务停止全部桥接会话
    /// </summary>
    public Task<BridgeIpcResponse> StopAllAsync(CancellationToken ct = default)
    {
        return SendAsync(new BridgeIpcRequest { Action = BridgeIpcProtocol.ActionStopAll }, ct);
    }

    /// <summary>
    /// 请求后台服务重新扫描系统物理通道并自动拉起尚未运行的桥接
    /// </summary>
    public Task<BridgeIpcResponse> ReloadAsync(CancellationToken ct = default)
    {
        return SendAsync(new BridgeIpcRequest { Action = BridgeIpcProtocol.ActionReload }, ct);
    }

    private async Task<BridgeIpcResponse> SendAsync(BridgeIpcRequest request, CancellationToken ct)
    {
        using var pipe = new NamedPipeClientStream(
            ".",
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(_connectTimeoutMs);
        await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);

        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        string payload = JsonSerializer.Serialize(request, JsonOptions);
        await writer.WriteLineAsync(payload).ConfigureAwait(false);

        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line))
        {
            return BridgeIpcResponse.Fail("后台桥接服务返回空响应。");
        }

        return JsonSerializer.Deserialize<BridgeIpcResponse>(line, JsonOptions)
               ?? BridgeIpcResponse.Fail("后台桥接服务响应反序列化失败。");
    }
}
