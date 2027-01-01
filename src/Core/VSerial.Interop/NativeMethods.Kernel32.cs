using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VSerial.Interop;

/// <summary>
/// VSerial 驱动返回的端口实时运行指标结构（与驱动端 VSERIAL_PORT_METRICS 严格 64 字节对齐）
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct VSERIAL_PORT_METRICS
{
    public uint StructSize;
    public uint IsOpen;
    public uint BaudRate;
    public uint ModemControl;
    public uint ModemStatus;
    public uint HoldReasons;
    public uint RxQueueUsed;
    public uint PendingWrites;
    public uint EmulateBaudRate;
    public uint IsBreakOn;
    public byte WordLength;
    public byte Parity;
    public byte StopBits;
    public byte Reserved;
    public uint Reserved2;
    public ulong RxBytesTotal;
    public ulong TxBytesTotal;
}

public static partial class NativeMethods
{
    // 自定义监控与波特率仿真控制 IOCTL
    public const uint IOCTL_VSERIAL_GET_PORT_METRICS = 0x001B2004;
    public const uint IOCTL_VSERIAL_SET_EMULATE_BAUD = 0x001B2008;

    // CreateFileW 常用标志
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    // PurgeComm 标志
    public const uint PURGE_TXABORT = 0x0001;
    public const uint PURGE_RXABORT = 0x0002;
    public const uint PURGE_TXCLEAR = 0x0004;
    public const uint PURGE_RXCLEAR = 0x0008;

    // 调制解调器与发送阻塞标志常量
    public const uint SERIAL_MCR_DTR = 0x01;
    public const uint SERIAL_MCR_RTS = 0x02;
    public const uint SERIAL_CTS_STATE = 0x10;
    public const uint SERIAL_DSR_STATE = 0x20;
    public const uint SERIAL_DCD_STATE = 0x80;

    public const uint SERIAL_TX_WAITING_FOR_CTS = 0x01;
    public const uint SERIAL_TX_WAITING_FOR_DSR = 0x02;
    public const uint SERIAL_TX_WAITING_FOR_DCD = 0x04;
    public const uint SERIAL_TX_WAITING_FOR_XON = 0x08;
    public const uint SERIAL_TX_WAITING_XOFF_SENT = 0x10;
    public const uint SERIAL_TX_WAITING_ON_BREAK = 0x20;

    /// <summary>
    /// Win32 串口设备控制块 DCB（严格 28 字节对齐）
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DCB
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags; // bit 0: fBinary=1, bit 4-5: fDtrControl, bit 12-13: fRtsControl
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public sbyte XonChar;
        public sbyte XoffChar;
        public sbyte ErrorChar;
        public sbyte EofChar;
        public sbyte EvtChar;
        public ushort wReserved1;
    }

    /// <summary>
    /// Win32 串口超时参数结构 COMMTIMEOUTS（严格 20 字节对齐）
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct COMMTIMEOUTS
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    /// <summary>
    /// 读取串口当前 DCB 配置
    /// </summary>
    [DllImport(KERNEL32_LIB, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCommState(SafeFileHandle hFile, ref DCB lpDCB);

    /// <summary>
    /// 应用串口 DCB 配置
    /// </summary>
    [DllImport(KERNEL32_LIB, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetCommState(SafeFileHandle hFile, ref DCB lpDCB);

    /// <summary>
    /// 设置串口读写超时参数
    /// </summary>
    [DllImport(KERNEL32_LIB, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetCommTimeouts(SafeFileHandle hFile, ref COMMTIMEOUTS lpCommTimeouts);

    /// <summary>
    /// 清空串口收发缓冲与取消挂起请求
    /// </summary>
    [DllImport(KERNEL32_LIB, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PurgeComm(SafeFileHandle hFile, uint dwFlags);

    /// <summary>
    /// 打开设备或文件句柄（主要用于打开 \\.\COMx\monitor 只读监控子路径）
    /// </summary>
    [DllImport(KERNEL32_LIB, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    /// <summary>
    /// 发送自定义监控查询 IOCTL 并接收 VSERIAL_PORT_METRICS 结构
    /// </summary>
    [DllImport(KERNEL32_LIB, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        out VSERIAL_PORT_METRICS lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped
    );

    /// <summary>
    /// 发送带 32 位整型输入参数的自定义控制 IOCTL
    /// </summary>
    [DllImport(KERNEL32_LIB, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref uint lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped
    );
}
