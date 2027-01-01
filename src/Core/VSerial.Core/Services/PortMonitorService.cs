using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using VSerial.Core.Logging;
using VSerial.Core.Models;
using VSerial.Interop;

namespace VSerial.Core.Services;

/// <summary>
/// 基于 \\.\COMx\monitor 只读子路径的无侵入实时监控服务实现
/// </summary>
public class PortMonitorService : IPortMonitorService
{
    private readonly IVSerialLogger _logger;
    private readonly ConcurrentDictionary<string, SampleState> _lastSamples = new(StringComparer.OrdinalIgnoreCase);

    public PortMonitorService(IVSerialLogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public Task<PortMetricsSnapshot> GetMetricsAsync(string portName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return QueryMetricsInternal(portName);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> SetEmulateBaudRateAsync(string portName, bool enabled, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return SetEmulateBaudRateInternal(portName, enabled);
        }, cancellationToken);
    }

    /// <summary>
    /// 根据两次采样计算实时字节速率（公开为静态方法便于单元测试）
    /// </summary>
    public static (double rxRate, double txRate) CalculateRates(
        ulong prevRx,
        ulong prevTx,
        DateTime prevTimeUtc,
        ulong currRx,
        ulong currTx,
        DateTime currTimeUtc)
    {
        double elapsedSec = (currTimeUtc - prevTimeUtc).TotalSeconds;
        if (elapsedSec <= 0.001)
        {
            return (0, 0);
        }

        double rxDelta = currRx >= prevRx ? (currRx - prevRx) : currRx;
        double txDelta = currTx >= prevTx ? (currTx - prevTx) : currTx;
        return (rxDelta / elapsedSec, txDelta / elapsedSec);
    }

    private PortMetricsSnapshot QueryMetricsInternal(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return new PortMetricsSnapshot { IsAvailable = false };
        }

        string norm = SystemPortDetector.NormalizePortName(portName);
        string monitorPath = $@"\\.\{norm}\monitor";

        using var handle = NativeMethods.CreateFileW(
            monitorPath,
            NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return new PortMetricsSnapshot
            {
                PortName = norm,
                IsAvailable = false
            };
        }

        bool ok = NativeMethods.DeviceIoControl(
            handle,
            NativeMethods.IOCTL_VSERIAL_GET_PORT_METRICS,
            IntPtr.Zero,
            0,
            out var raw,
            (uint)Marshal.SizeOf<VSERIAL_PORT_METRICS>(),
            out uint returned,
            IntPtr.Zero);

        if (!ok || returned < Marshal.SizeOf<VSERIAL_PORT_METRICS>())
        {
            _logger.Debug($"查询端口 {norm} 实时指标失败，Win32 错误码: {Marshal.GetLastWin32Error()}");
            return new PortMetricsSnapshot
            {
                PortName = norm,
                IsAvailable = false
            };
        }

        DateTime nowUtc = DateTime.UtcNow;
        double rxRate = 0;
        double txRate = 0;

        if (_lastSamples.TryGetValue(norm, out var prev))
        {
            (rxRate, txRate) = CalculateRates(
                prev.RxBytes,
                prev.TxBytes,
                prev.TimestampUtc,
                raw.RxBytesTotal,
                raw.TxBytesTotal,
                nowUtc);
        }

        _lastSamples[norm] = new SampleState(raw.RxBytesTotal, raw.TxBytesTotal, nowUtc);

        return new PortMetricsSnapshot
        {
            PortName = norm,
            IsAvailable = true,
            IsOpen = raw.IsOpen != 0,
            BaudRate = raw.BaudRate,
            WordLength = raw.WordLength,
            Parity = raw.Parity,
            StopBits = raw.StopBits,
            IsRtsOn = (raw.ModemControl & NativeMethods.SERIAL_MCR_RTS) != 0,
            IsCtsOn = (raw.ModemStatus & NativeMethods.SERIAL_CTS_STATE) != 0,
            IsDtrOn = (raw.ModemControl & NativeMethods.SERIAL_MCR_DTR) != 0,
            IsDsrOn = (raw.ModemStatus & NativeMethods.SERIAL_DSR_STATE) != 0,
            IsDcdOn = (raw.ModemStatus & NativeMethods.SERIAL_DCD_STATE) != 0,
            IsBreakOn = raw.IsBreakOn != 0,
            HoldReasons = raw.HoldReasons,
            RxBytesTotal = raw.RxBytesTotal,
            TxBytesTotal = raw.TxBytesTotal,
            RxBytesPerSec = rxRate,
            TxBytesPerSec = txRate,
            RxQueueUsed = raw.RxQueueUsed,
            PendingWrites = raw.PendingWrites,
            EmulateBaudRate = raw.EmulateBaudRate != 0,
            TimestampUtc = nowUtc
        };
    }

    private bool SetEmulateBaudRateInternal(string portName, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            return false;
        }

        string norm = SystemPortDetector.NormalizePortName(portName);
        string monitorPath = $@"\\.\{norm}\monitor";

        using var handle = NativeMethods.CreateFileW(
            monitorPath,
            NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return false;
        }

        uint value = enabled ? 1u : 0u;
        return NativeMethods.DeviceIoControl(
            handle,
            NativeMethods.IOCTL_VSERIAL_SET_EMULATE_BAUD,
            ref value,
            sizeof(uint),
            IntPtr.Zero,
            0,
            out _,
            IntPtr.Zero);
    }

    private readonly record struct SampleState(ulong RxBytes, ulong TxBytes, DateTime TimestampUtc);
}
