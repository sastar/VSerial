using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Logging;

namespace VSerial.Core.Services.BridgeIpc;

/// <summary>
/// 后台物理串口桥接服务 Named Pipe IPC 服务端
/// </summary>
public sealed class BridgeIpcServer : IDisposable
{
    private readonly string _pipeName;
    private readonly IHardwarePortBridgeService _bridgeService;
    private readonly Func<CancellationToken, Task>? _reloadHandler;
    private readonly IVSerialLogger _logger;
    private readonly ConcurrentDictionary<int, bool> _knownChannels = new();
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public BridgeIpcServer(
        IHardwarePortBridgeService bridgeService,
        string pipeName = BridgeIpcProtocol.PipeName,
        Func<CancellationToken, Task>? reloadHandler = null,
        IVSerialLogger? logger = null)
    {
        _bridgeService = bridgeService ?? throw new ArgumentNullException(nameof(bridgeService));
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? BridgeIpcProtocol.PipeName : pipeName;
        _reloadHandler = reloadHandler;
        _logger = logger ?? NullLogger.Instance;
        _bridgeService.BridgeStateChanged += OnBridgeStateChanged;
    }

    private void OnBridgeStateChanged(int channelId, bool isRunning, string? error)
    {
        _knownChannels[channelId] = isRunning;
    }

    /// <summary>
    /// 启动 IPC 管道监听循环
    /// </summary>
    public void Start()
    {
        if (_cts != null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _logger.Info($"BridgeIpcServer 已启动，监听管道 \\\\.\\pipe\\{_pipeName}");
    }

    /// <summary>
    /// 停止 IPC 管道监听循环
    /// </summary>
    public async Task StopAsync()
    {
        if (_cts == null)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // 忽略重复取消
        }

        if (_acceptLoopTask != null)
        {
            try
            {
                await Task.WhenAny(_acceptLoopTask, Task.Delay(1000)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略
            }
        }

        _cts.Dispose();
        _cts = null;
        _acceptLoopTask = null;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateSecuredPipeStream();
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // 每个连接独立异步处理，避免慢请求阻塞后续客户端
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connected, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                _logger.Warning($"IPC 管道等待连接异常: {ex.Message}");
                try
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    private NamedPipeServerStream CreateSecuredPipeStream()
    {
        var pipeSecurity = new PipeSecurity();
        // 允许本机管理员、系统服务与已登录用户访问控制管道，避免混合权限通信被拒
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 4096,
            pipeSecurity);
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                BridgeIpcRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<BridgeIpcRequest>(line, JsonOptions);
                }
                catch (Exception ex)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(BridgeIpcResponse.Fail($"请求 JSON 解析失败: {ex.Message}"), JsonOptions)).ConfigureAwait(false);
                    return;
                }

                var response = await DispatchAsync(request, ct).ConfigureAwait(false);
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 服务停止
            }
            catch (Exception ex)
            {
                _logger.Debug($"处理 IPC 客户端连接异常: {ex.Message}");
            }
        }
    }

    private async Task<BridgeIpcResponse> DispatchAsync(BridgeIpcRequest? request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Action))
        {
            return BridgeIpcResponse.Fail("IPC 请求缺少 Action 字段。");
        }

        try
        {
            switch (request.Action.Trim().ToLowerInvariant())
            {
                case BridgeIpcProtocol.ActionPing:
                    return BuildStatusResponse();

                case BridgeIpcProtocol.ActionStatus:
                    return BuildStatusResponse();

                case BridgeIpcProtocol.ActionStart:
                    if (request.Bindings == null || request.Bindings.Count == 0)
                    {
                        return BridgeIpcResponse.Fail("启动桥接请求缺少 Bindings 参数。");
                    }

                    var bindings = request.Bindings
                        .Select(b => (b.PhysicalPort, b.VirtualBridgePort))
                        .ToList();
                    var peers = request.PeerVirtualPorts ?? new List<string>();
                    _knownChannels[request.ChannelId] = false;
                    await _bridgeService.StartBridgesAsync(request.ChannelId, bindings, peers, ct).ConfigureAwait(false);
                    _knownChannels[request.ChannelId] = true;
                    return BuildStatusResponse();

                case BridgeIpcProtocol.ActionStop:
                    await _bridgeService.StopBridgeAsync(request.ChannelId).ConfigureAwait(false);
                    _knownChannels[request.ChannelId] = false;
                    return BuildStatusResponse();

                case BridgeIpcProtocol.ActionStopAll:
                    await _bridgeService.StopAllAsync().ConfigureAwait(false);
                    foreach (var key in _knownChannels.Keys.ToList())
                    {
                        _knownChannels[key] = false;
                    }
                    return BuildStatusResponse();

                case BridgeIpcProtocol.ActionReload:
                    if (_reloadHandler != null)
                    {
                        await _reloadHandler(ct).ConfigureAwait(false);
                    }
                    return BuildStatusResponse();

                default:
                    return BridgeIpcResponse.Fail($"未知的 IPC 指令: {request.Action}");
            }
        }
        catch (Exception ex)
        {
            return BridgeIpcResponse.Fail(ex.Message);
        }
    }

    private BridgeIpcResponse BuildStatusResponse()
    {
        var running = new List<int>();
        var errors = new Dictionary<int, string?>();

        foreach (var chId in _knownChannels.Keys)
        {
            if (_bridgeService.IsBridgeRunning(chId))
            {
                running.Add(chId);
            }
            string? err = _bridgeService.GetBridgeError(chId);
            if (!string.IsNullOrWhiteSpace(err))
            {
                errors[chId] = err;
            }
        }

        return BridgeIpcResponse.Ok(running, errors);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _bridgeService.BridgeStateChanged -= OnBridgeStateChanged;
        StopAsync().GetAwaiter().GetResult();
    }
}
