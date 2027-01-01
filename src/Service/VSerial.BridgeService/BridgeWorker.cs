using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VSerial.Core.Logging;
using VSerial.Core.Models;
using VSerial.Core.Services;
using VSerial.Core.Services.BridgeIpc;

namespace VSerial.BridgeService;

/// <summary>
/// 后台常驻物理串口桥接服务 Worker：开机自启托管 Split/Join 桥接与 Named Pipe 控制端
/// </summary>
public sealed class BridgeWorker : BackgroundService
{
    private readonly ILogger<BridgeWorker> _logger;
    private readonly IVSerialLogger _vserialLogger;
    private readonly VSerialService _vserialService;
    private readonly HardwarePortBridgeService _bridgeService;
    private readonly BridgeIpcServer _ipcServer;

    public BridgeWorker(ILogger<BridgeWorker> logger)
    {
        _logger = logger;
        _vserialLogger = new LoggerAdapter(logger);
        var monitorService = new PortMonitorService(_vserialLogger);
        _vserialService = new VSerialService(_vserialLogger);
        // 后台服务模式开启断线退避自动重连
        _bridgeService = new HardwarePortBridgeService(monitorService, _vserialLogger, autoReconnect: true);
        _ipcServer = new BridgeIpcServer(
            _bridgeService,
            BridgeIpcProtocol.PipeName,
            ReloadChannelsAsync,
            _vserialLogger);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("VSerialBridge 后台服务正在启动...");
        _ipcServer.Start();

        // 首次启动时自动拉起系统中所有已就绪的物理串口桥接通道
        await ReloadChannelsAsync(stoppingToken).ConfigureAwait(false);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止服务
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("VSerialBridge 后台服务正在优雅停止...");
        await _ipcServer.StopAsync().ConfigureAwait(false);
        await _bridgeService.StopAllAsync().ConfigureAwait(false);
        _ipcServer.Dispose();
        _bridgeService.Dispose();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReloadChannelsAsync(CancellationToken ct)
    {
        try
        {
            var pairs = await _vserialService.GetPairsAsync(ct).ConfigureAwait(false);
            foreach (var p in pairs)
            {
                if (!p.HasPhysicalPort || p.Status != PairStatus.Normal || _bridgeService.IsBridgeRunning(p.PairId))
                {
                    continue;
                }

                var bindings = p.BridgeBindings
                    .Select(b => (b.PhysicalPort, b.VirtualPort))
                    .ToList();
                if (bindings.Count == 0)
                {
                    continue;
                }

                var peers = (p.ChannelType == ChannelType.Split ? p.TargetPorts : p.SourcePorts)
                    .Where(x => !x.IsPhysicalBridge)
                    .Select(x => x.PortName)
                    .ToList();
                if (peers.Count == 0)
                {
                    peers = p.AllPorts
                        .Where(x => !x.IsPhysicalBridge)
                        .Select(x => x.PortName)
                        .ToList();
                }

                try
                {
                    await _bridgeService.StartBridgesAsync(p.PairId, bindings, peers, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("自动启动通道 {ChannelId} 桥接失败（等待设备就绪或重连）: {Error}", p.PairId, ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "扫描物理桥接通道时发生异常");
        }
    }

    private sealed class LoggerAdapter : IVSerialLogger
    {
        private readonly ILogger _inner;

        public LoggerAdapter(ILogger inner)
        {
            _inner = inner;
        }

        public void Debug(string message) => _inner.LogDebug("{Message}", message);
        public void Info(string message) => _inner.LogInformation("{Message}", message);
        public void Warning(string message) => _inner.LogWarning("{Message}", message);
        public void Error(string message, Exception? exception = null) => _inner.LogError(exception, "{Message}", message);
    }
}
