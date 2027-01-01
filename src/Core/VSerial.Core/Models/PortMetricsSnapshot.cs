using System;
using System.Collections.Generic;
using VSerial.Interop;

namespace VSerial.Core.Models;

/// <summary>
/// 单个虚拟串口的实时运行指标快照
/// </summary>
public class PortMetricsSnapshot
{
    public string PortName { get; set; } = string.Empty;
    public string? DisplayNameOverride { get; set; }
    public bool IsPhysicalBridge { get; set; }
    public string DisplayPortName => !string.IsNullOrWhiteSpace(DisplayNameOverride) ? DisplayNameOverride! : PortName;
    public bool IsAvailable { get; set; }
    public bool IsOpen { get; set; }
    public uint BaudRate { get; set; }
    public byte WordLength { get; set; } = 8;
    public byte Parity { get; set; }
    public byte StopBits { get; set; }
    public bool IsRtsOn { get; set; }
    public bool IsCtsOn { get; set; }
    public bool IsDtrOn { get; set; }
    public bool IsDsrOn { get; set; }
    public bool IsDcdOn { get; set; }
    public bool IsBreakOn { get; set; }
    public uint HoldReasons { get; set; }
    public ulong RxBytesTotal { get; set; }
    public ulong TxBytesTotal { get; set; }
    public double RxBytesPerSec { get; set; }
    public double TxBytesPerSec { get; set; }
    public uint RxQueueUsed { get; set; }
    public uint PendingWrites { get; set; }
    public bool EmulateBaudRate { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 格式化串口帧参数（如 "115200 8N1"）
    /// </summary>
    public string LineFormat
    {
        get
        {
            string parityChar = Parity switch
            {
                1 => "O",
                2 => "E",
                3 => "M",
                4 => "S",
                _ => "N"
            };
            string stopText = StopBits switch
            {
                1 => "1.5",
                2 => "2",
                _ => "1"
            };
            return $"{BaudRate} {WordLength}{parityChar}{stopText}";
        }
    }

    /// <summary>
    /// 阻塞原因简短描述列表
    /// </summary>
    public bool IsTxHeld => HoldReasons != 0;

    public string HoldReasonSummary
    {
        get
        {
            if (HoldReasons == 0)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            if ((HoldReasons & NativeConstants_WaitMask.Cts) != 0) parts.Add("CTS");
            if ((HoldReasons & NativeConstants_WaitMask.Dsr) != 0) parts.Add("DSR");
            if ((HoldReasons & NativeConstants_WaitMask.Dcd) != 0) parts.Add("DCD");
            if ((HoldReasons & NativeConstants_WaitMask.Xon) != 0) parts.Add("XOFF");
            if ((HoldReasons & NativeConstants_WaitMask.Break) != 0) parts.Add("BREAK");
            return string.Join(" / ", parts);
        }
    }

    /// <summary>
    /// 字节速率格式化文本
    /// </summary>
    public string RxRateDisplay => FormatRate(RxBytesPerSec);
    public string TxRateDisplay => FormatRate(TxBytesPerSec);

    public static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec >= 1024 * 1024)
        {
            return $"{bytesPerSec / (1024 * 1024):F2} MB/s";
        }
        if (bytesPerSec >= 1024)
        {
            return $"{bytesPerSec / 1024:F1} KB/s";
        }
        return $"{bytesPerSec:F0} B/s";
    }

    private static class NativeConstants_WaitMask
    {
        public const uint Cts = NativeMethods.SERIAL_TX_WAITING_FOR_CTS;
        public const uint Dsr = NativeMethods.SERIAL_TX_WAITING_FOR_DSR;
        public const uint Dcd = NativeMethods.SERIAL_TX_WAITING_FOR_DCD;
        public const uint Xon = NativeMethods.SERIAL_TX_WAITING_FOR_XON;
        public const uint Break = NativeMethods.SERIAL_TX_WAITING_ON_BREAK;
    }
}
