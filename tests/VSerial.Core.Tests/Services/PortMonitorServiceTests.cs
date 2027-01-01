using System;
using System.Runtime.InteropServices;
using VSerial.Core.Models;
using VSerial.Core.Services;
using VSerial.Interop;
using Xunit;

namespace VSerial.Core.Tests.Services;

/// <summary>
/// 实时监控指标模型与速率计算单元测试
/// </summary>
public class PortMonitorServiceTests
{
    [Fact]
    public void MetricsStructSize_ShouldMatchNative64Bytes()
    {
        Assert.Equal(64, Marshal.SizeOf<VSERIAL_PORT_METRICS>());
    }

    [Fact]
    public void CalculateRates_ShouldComputeBytesPerSecondAccurately()
    {
        var t0 = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddMilliseconds(500);

        var (rxRate, txRate) = PortMonitorService.CalculateRates(100, 200, t0, 600, 1200, t1);

        Assert.Equal(1000.0, rxRate, 1);
        Assert.Equal(2000.0, txRate, 1);
    }

    [Fact]
    public void CalculateRates_WhenCounterResets_ShouldReturnCurrentCountOverElapsed()
    {
        var t0 = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddSeconds(1);

        var (rxRate, txRate) = PortMonitorService.CalculateRates(5000, 8000, t0, 300, 400, t1);

        Assert.Equal(300.0, rxRate, 1);
        Assert.Equal(400.0, txRate, 1);
    }

    [Fact]
    public void LineFormat_And_HoldReasonSummary_ShouldFormatCorrectly()
    {
        var snapshot = new PortMetricsSnapshot
        {
            BaudRate = 115200,
            WordLength = 8,
            Parity = 2,
            StopBits = 2,
            HoldReasons = NativeMethods.SERIAL_TX_WAITING_FOR_CTS | NativeMethods.SERIAL_TX_WAITING_ON_BREAK
        };

        Assert.Equal("115200 8E2", snapshot.LineFormat);
        Assert.True(snapshot.IsTxHeld);
        Assert.Contains("CTS", snapshot.HoldReasonSummary);
        Assert.Contains("BREAK", snapshot.HoldReasonSummary);
    }

    [Fact]
    public void FormatRate_ShouldUseReadableUnits()
    {
        Assert.Equal("512 B/s", PortMetricsSnapshot.FormatRate(512));
        Assert.Equal("2.0 KB/s", PortMetricsSnapshot.FormatRate(2048));
        Assert.Equal("1.50 MB/s", PortMetricsSnapshot.FormatRate(1.5 * 1024 * 1024));
    }
}
