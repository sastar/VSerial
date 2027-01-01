using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using VSerial.Core.Logging;
using VSerial.Interop;

namespace VSerial.Core.Services;

/// <summary>
/// 可测试的串口双工流封装，屏蔽真实 Win32 句柄与内存模拟流的差异
/// </summary>
public sealed class PortStreamHandle : IDisposable
{
    public Stream Stream { get; }
    public Action<uint, byte, byte, byte>? ApplyLineSettings { get; }
    private readonly Action? _disposeAction;

    public PortStreamHandle(
        Stream stream,
        Action<uint, byte, byte, byte>? applyLineSettings = null,
        Action? disposeAction = null)
    {
        Stream = stream;
        ApplyLineSettings = applyLineSettings;
        _disposeAction = disposeAction;
    }

    public void Dispose()
    {
        try
        {
            Stream.Dispose();
        }
        catch
        {
            // 忽略关闭期间的瞬时异常
        }
        _disposeAction?.Invoke();
    }
}

/// <summary>
/// 高性能异步物理硬件串口桥接引擎，支持 Split 单物理口分流与 Join 多物理口汇聚
/// </summary>
public class HardwarePortBridgeService : IHardwarePortBridgeService
{
    private const int BridgeBufferSize = 16384;
    private readonly IPortMonitorService _monitorService;
    private readonly IVSerialLogger _logger;
    private readonly Func<string, PortStreamHandle> _streamFactory;
    private readonly bool _autoReconnect;
    private readonly ConcurrentDictionary<int, BridgeGroupSession> _sessions = new();
    private readonly ConcurrentDictionary<int, string?> _lastErrors = new();
    private bool _disposed;

    public event Action<int, bool, string?>? BridgeStateChanged;

    public HardwarePortBridgeService(
        IPortMonitorService? monitorService = null,
        IVSerialLogger? logger = null,
        Func<string, PortStreamHandle>? streamFactory = null,
        bool autoReconnect = false)
    {
        _monitorService = monitorService ?? new PortMonitorService(logger);
        _logger = logger ?? NullLogger.Instance;
        _streamFactory = streamFactory ?? OpenWin32SerialPort;
        _autoReconnect = autoReconnect;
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
        await StopBridgeAsync(channelId);

        if (bindings == null || bindings.Count == 0)
        {
            return;
        }

        var normBindings = bindings
            .Select(b => (PhysicalPort: SystemPortDetector.NormalizePortName(b.PhysicalPort), VirtualPort: SystemPortDetector.NormalizePortName(b.VirtualBridgePort)))
            .ToList();

        var openedLegs = OpenBridgeLegs(normBindings, channelId);

        _lastErrors[channelId] = null;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var session = new BridgeGroupSession(channelId, normBindings, openedLegs, peerVirtualPorts.ToList(), cts);
        _sessions[channelId] = session;

        session.RunnerTask = Task.Run(() => RunGroupSessionAsync(session));
        _logger.Info($"已启动通道 {channelId} 物理串口桥接（共 {openedLegs.Count} 组）: {string.Join(", ", openedLegs.Select(l => $"{l.PhysicalPort}<->{l.VirtualPort}"))}");
        BridgeStateChanged?.Invoke(channelId, true, null);
    }

    private List<BridgeLeg> OpenBridgeLegs(IReadOnlyList<(string PhysicalPort, string VirtualPort)> normBindings, int channelId)
    {
        var openedLegs = new List<BridgeLeg>();
        try
        {
            foreach (var (normPhys, normVirt) in normBindings)
            {
                PortStreamHandle? physHandle = null;
                PortStreamHandle? virtHandle = null;
                try
                {
                    physHandle = _streamFactory(normPhys);
                    virtHandle = _streamFactory(normVirt);
                    openedLegs.Add(new BridgeLeg(normPhys, normVirt, physHandle, virtHandle));
                }
                catch
                {
                    physHandle?.Dispose();
                    virtHandle?.Dispose();
                    throw;
                }
            }
            return openedLegs;
        }
        catch (Exception ex)
        {
            foreach (var leg in openedLegs)
            {
                leg.Dispose();
            }
            _lastErrors[channelId] = ex.Message;
            _logger.Error($"启动通道 {channelId} 物理串口桥接失败: {ex.Message}", ex);
            BridgeStateChanged?.Invoke(channelId, false, ex.Message);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task StopBridgeAsync(int channelId)
    {
        if (!_sessions.TryRemove(channelId, out var session))
        {
            return;
        }

        try
        {
            session.Cts.Cancel();
        }
        catch
        {
            // 忽略重复取消
        }

        session.DisposeHandles();

        if (session.RunnerTask != null)
        {
            try
            {
                await Task.WhenAny(session.RunnerTask, Task.Delay(1000));
            }
            catch
            {
                // 忽略后台任务取消异常
            }
        }

        session.Cts.Dispose();
        _logger.Info($"已停止通道 {channelId} 物理串口桥接。");
        BridgeStateChanged?.Invoke(channelId, false, _lastErrors.GetValueOrDefault(channelId));
    }

    /// <inheritdoc />
    public async Task StopAllAsync()
    {
        var ids = _sessions.Keys.ToList();
        foreach (var id in ids)
        {
            await StopBridgeAsync(id);
        }
    }

    /// <inheritdoc />
    public bool IsBridgeRunning(int channelId) => _sessions.ContainsKey(channelId);

    /// <inheritdoc />
    public string? GetBridgeError(int channelId) => _lastErrors.GetValueOrDefault(channelId);

    private async Task RunGroupSessionAsync(BridgeGroupSession session)
    {
        var outerToken = session.Cts.Token;
        int reconnectAttempt = 0;

        while (!outerToken.IsCancellationRequested)
        {
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
            var token = attemptCts.Token;
            var currentLegs = session.Legs;
            var tasks = new List<Task>(currentLegs.Count * 2 + 1);

            foreach (var leg in currentLegs)
            {
                tasks.Add(PumpAsync(leg.Physical.Stream, leg.VirtualBridge.Stream, token));
                tasks.Add(PumpAsync(leg.VirtualBridge.Stream, leg.Physical.Stream, token));
            }

            var syncTask = SyncLineSettingsAsync(session, token);
            string? errorMsg = null;

            try
            {
                var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                await finished.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (outerToken.IsCancellationRequested)
            {
                // 主动停止
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                _lastErrors[session.ChannelId] = errorMsg;
                _logger.Warning($"通道 {session.ChannelId} 物理串口桥接中断: {errorMsg}");
            }
            finally
            {
                try
                {
                    attemptCts.Cancel();
                }
                catch
                {
                    // 忽略
                }

                tasks.Add(syncTask);
                await Task.WhenAll(tasks.Select(IgnoreCancelAsync)).ConfigureAwait(false);
                session.DisposeHandles();
            }

            if (outerToken.IsCancellationRequested || !_autoReconnect)
            {
                if (_sessions.TryRemove(session.ChannelId, out _))
                {
                    BridgeStateChanged?.Invoke(session.ChannelId, false, errorMsg);
                }
                return;
            }

            // 后台服务模式：物理串口热拔插断线后按退避间隔（1s -> 2s -> 3s）自动重连
            BridgeStateChanged?.Invoke(session.ChannelId, false, errorMsg);
            while (!outerToken.IsCancellationRequested)
            {
                reconnectAttempt++;
                int delaySeconds = Math.Min(reconnectAttempt, 3);
                _logger.Info($"通道 {session.ChannelId} 将在 {delaySeconds} 秒后尝试重连物理串口（第 {reconnectAttempt} 次）...");

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), outerToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _sessions.TryRemove(session.ChannelId, out _);
                    return;
                }

                try
                {
                    var newLegs = OpenBridgeLegs(session.Bindings, session.ChannelId);
                    session.ReplaceLegs(newLegs);
                    reconnectAttempt = 0;
                    _lastErrors[session.ChannelId] = null;
                    _logger.Info($"通道 {session.ChannelId} 物理串口桥接已自动重连恢复。");
                    BridgeStateChanged?.Invoke(session.ChannelId, true, null);
                    break;
                }
                catch (Exception retryEx)
                {
                    _lastErrors[session.ChannelId] = retryEx.Message;
                }
            }
        }

        if (_sessions.TryRemove(session.ChannelId, out _))
        {
            BridgeStateChanged?.Invoke(session.ChannelId, false, _lastErrors.GetValueOrDefault(session.ChannelId));
        }
    }

    private static async Task PumpAsync(Stream source, Stream target, CancellationToken ct)
    {
        byte[] buffer = new byte[BridgeBufferSize];
        while (!ct.IsCancellationRequested)
        {
            long startTick = Environment.TickCount64;
            int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                // 正常串口 COMMTIMEOUTS 超时返回 0 直接继续；仅在瞬间返回（<2ms，如内存流 EOF 或异常句柄）时让出避免忙等
                if (Environment.TickCount64 - startTick < 2)
                {
                    await Task.Delay(2, ct).ConfigureAwait(false);
                }
                continue;
            }

            // OVERLAPPED 串口写直达驱动内核，无需逐包调用冗余 FlushAsync
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private async Task SyncLineSettingsAsync(BridgeGroupSession session, CancellationToken ct)
    {
        if (session.PeerVirtualPorts.Count == 0 || session.Legs.All(l => l.Physical.ApplyLineSettings == null))
        {
            return;
        }

        uint lastBaud = 0;
        byte lastWord = 0;
        byte lastParity = 255;
        byte lastStop = 255;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                foreach (var portName in session.PeerVirtualPorts)
                {
                    var metrics = await _monitorService.GetMetricsAsync(portName, ct).ConfigureAwait(false);
                    if (metrics.IsAvailable && metrics.IsOpen && metrics.BaudRate > 0)
                    {
                        if (metrics.BaudRate != lastBaud ||
                            metrics.WordLength != lastWord ||
                            metrics.Parity != lastParity ||
                            metrics.StopBits != lastStop)
                        {
                            foreach (var leg in session.Legs)
                            {
                                leg.Physical.ApplyLineSettings?.Invoke(
                                    metrics.BaudRate,
                                    metrics.WordLength,
                                    metrics.Parity,
                                    metrics.StopBits);
                            }

                            lastBaud = metrics.BaudRate;
                            lastWord = metrics.WordLength;
                            lastParity = metrics.Parity;
                            lastStop = metrics.StopBits;

                            _logger.Info($"通道 {session.ChannelId} 同步物理串口参数: {metrics.LineFormat}");
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // 忽略瞬时监控查询异常
            }

            await Task.Delay(300, ct).ConfigureAwait(false);
        }
    }

    private static async Task IgnoreCancelAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // 忽略取消或关闭引发的异常
        }
    }

    private static PortStreamHandle OpenWin32SerialPort(string portName)
    {
        string path = $@"\\.\{portName}";
        var handle = NativeMethods.CreateFileW(
            path,
            NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
            0,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"无法打开串口 {portName}（Win32 错误码 {err}，请确认未被其他程序占用）。");
        }

        // 设置默认 115200 8N1、二进制直通、启用 DTR/RTS 并关闭流控阻塞
        ApplyDcb(handle, 115200, 8, 0, 0);

        var timeouts = new NativeMethods.COMMTIMEOUTS
        {
            ReadIntervalTimeout = 10,
            ReadTotalTimeoutMultiplier = 0,
            ReadTotalTimeoutConstant = 50,
            WriteTotalTimeoutMultiplier = 0,
            WriteTotalTimeoutConstant = 1000
        };
        NativeMethods.SetCommTimeouts(handle, ref timeouts);
        NativeMethods.PurgeComm(
            handle,
            NativeMethods.PURGE_TXABORT | NativeMethods.PURGE_RXABORT | NativeMethods.PURGE_TXCLEAR | NativeMethods.PURGE_RXCLEAR);

        var stream = new FileStream(handle, FileAccess.ReadWrite, BridgeBufferSize, isAsync: true);
        return new PortStreamHandle(
            stream,
            applyLineSettings: (baud, bits, parity, stop) =>
            {
                if (!handle.IsInvalid && !handle.IsClosed)
                {
                    ApplyDcb(handle, baud, bits, parity, stop);
                }
            });
    }

    private static void ApplyDcb(SafeFileHandle handle, uint baudRate, byte byteSize, byte parity, byte stopBits)
    {
        var dcb = new NativeMethods.DCB
        {
            DCBlength = (uint)Marshal.SizeOf<NativeMethods.DCB>()
        };
        NativeMethods.GetCommState(handle, ref dcb);
        dcb.BaudRate = baudRate;
        dcb.ByteSize = byteSize > 0 ? byteSize : (byte)8;
        dcb.Parity = parity;
        dcb.StopBits = stopBits;
        // fBinary=1 (bit 0), fDtrControl=ENABLE (bit 4), fRtsControl=ENABLE (bit 12)
        dcb.Flags = 0x0001u | (1u << 4) | (1u << 12);
        NativeMethods.SetCommState(handle, ref dcb);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        StopAllAsync().GetAwaiter().GetResult();
    }

    private sealed class BridgeLeg : IDisposable
    {
        public string PhysicalPort { get; }
        public string VirtualPort { get; }
        public PortStreamHandle Physical { get; }
        public PortStreamHandle VirtualBridge { get; }

        public BridgeLeg(string physicalPort, string virtualPort, PortStreamHandle physical, PortStreamHandle virtualBridge)
        {
            PhysicalPort = physicalPort;
            VirtualPort = virtualPort;
            Physical = physical;
            VirtualBridge = virtualBridge;
        }

        public void Dispose()
        {
            Physical.Dispose();
            VirtualBridge.Dispose();
        }
    }

    private sealed class BridgeGroupSession
    {
        private readonly object _legsLock = new();
        public int ChannelId { get; }
        public IReadOnlyList<(string PhysicalPort, string VirtualPort)> Bindings { get; }
        public List<BridgeLeg> Legs { get; private set; }
        public List<string> PeerVirtualPorts { get; }
        public CancellationTokenSource Cts { get; }
        public Task? RunnerTask { get; set; }

        public BridgeGroupSession(
            int channelId,
            IReadOnlyList<(string PhysicalPort, string VirtualPort)> bindings,
            List<BridgeLeg> legs,
            List<string> peerVirtualPorts,
            CancellationTokenSource cts)
        {
            ChannelId = channelId;
            Bindings = bindings;
            Legs = legs;
            PeerVirtualPorts = peerVirtualPorts;
            Cts = cts;
        }

        public void ReplaceLegs(List<BridgeLeg> newLegs)
        {
            lock (_legsLock)
            {
                Legs = newLegs;
            }
        }

        public void DisposeHandles()
        {
            List<BridgeLeg> toDispose;
            lock (_legsLock)
            {
                toDispose = Legs;
                Legs = new List<BridgeLeg>();
            }
            foreach (var leg in toDispose)
            {
                leg.Dispose();
            }
        }
    }
}
