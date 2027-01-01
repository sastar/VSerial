/*++

Copyright (C) Microsoft Corporation, All Rights Reserved

Module Name:

    Device.h

Abstract:

    This module contains the type definitions for the VirtualSerial sample
    driver's device callback class.

Environment:

    Windows Driver Framework

--*/

#pragma once

#include "ringbuffer.h"

#define SYMBOLIC_LINK_NAME_LENGTH   64
#define SYMBOLIC_LINK_NAME_PREFIX   L"\\DosDevices\\Global\\"
#define REG_PATH_DEVICEMAP          L"HARDWARE\\DEVICEMAP"
#define SERIAL_DEVICE_MAP           L"SERIALCOMM"
#define REG_VALUENAME_PORTNAME      L"PortName"
#define REG_PATH_SERIALCOMM         REG_PATH_DEVICEMAP L"\\" SERIAL_DEVICE_MAP

typedef struct _DEVICE_CONTEXT
{
    WDFDEVICE       Device;

    ULONG           BaudRate;

    ULONG           ModemControlRegister;

    ULONG           FifoControlRegister;

    ULONG           LineControlRegister;

    UCHAR           ValidDataMask;

    SERIAL_TIMEOUTS Timeouts;

    BOOLEAN         CreatedLegacyHardwareKey;

    PWSTR           PdoName;

    // 成对/多端口虚拟串口配置与通道引用
    ULONG                   PairId;
    ULONG                   PairRole;
    ULONG                   ChannelType;
    struct _SERIAL_PAIR_CHANNEL *PairChannel;

    // 独立接收环形缓冲区（支持 Pair / Loopback / Split / Join / Bundle）
    RING_BUFFER             RxBuffer;
    PBYTE                   RxRawBuffer;

    // 综合流控计算后的实际生效控制线输出 (MCR)
    ULONG                   EffectiveModemControl;

    // I/O 队列与事件同步
    WDFQUEUE                ReadQueue;
    WDFQUEUE                WriteQueue;
    WDFQUEUE                WaitMaskQueue;
    WDFTIMER                ReadTimeoutTimer;
    WDFTIMER                WriteTimeoutTimer;
    ULONG                   WaitMask;
    ULONG                   HistoryEvents;
    ULONG                   ModemStatus;
    WCHAR                   PortName[32];

    // 流控运行状态标志
    BOOLEAN                 TxHeldByXoff;
    BOOLEAN                 AutoRtsDeasserted;
    BOOLEAN                 AutoDtrDeasserted;
    BOOLEAN                 AutoXoffSent;

    // 实时流量统计（供监控面板与 IOCTL_SERIAL_GET_STATS 查询）
    ULONGLONG               RxBytesTotal;
    ULONGLONG               TxBytesTotal;

    // 波特率仿真限速控制（令牌桶）
    BOOLEAN                 EmulateBaudRate;
    WDFTIMER                BaudPaceTimer;
    ULONGLONG               LastPaceTickMs;
    ULONGLONG               TxBitBudget;

    // 串口通信错误标志（供 ClearCommError / GET_COMMSTATUS 读后清零）
    ULONG                   CommErrors;

    // 串口独占访问控制状态
    volatile LONG           IsOpen;
    WDFFILEOBJECT           ActiveFileObject;

    // 流控与特殊字符设置 (兼容 Qt / VOFA+ / Win32 API)
    SERIAL_HANDFLOW         HandFlow;
    SERIAL_CHARS            SpecialChars;

} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

// 文件对象级上下文，区分只读监控句柄与正常独占串口句柄
typedef struct _FILE_CONTEXT
{
    BOOLEAN                 IsMonitor;
} FILE_CONTEXT, *PFILE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(FILE_CONTEXT, GetFileContext);

// 请求级上下文，用于记录分片写请求的累计写入字节数
typedef struct _REQUEST_CONTEXT
{
    size_t                  BytesWritten;
} REQUEST_CONTEXT, *PREQUEST_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(REQUEST_CONTEXT, GetRequestContext);

EVT_WDF_DEVICE_FILE_CREATE  EvtDeviceFileCreate;
EVT_WDF_FILE_CLEANUP        EvtFileCleanup;
EVT_WDF_FILE_CLOSE          EvtFileClose;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DEVICE_CONTEXT, GetDeviceContext);


NTSTATUS
DeviceCreate(
    _In_  WDFDRIVER         Driver,
    _In_  PWDFDEVICE_INIT   DeviceInit,
    _Out_ PDEVICE_CONTEXT   *DeviceContext
    );

NTSTATUS
DeviceConfigure(
    _In_  PDEVICE_CONTEXT   DeviceContext
    );

NTSTATUS
DeviceGetPdoName(
    _In_  PDEVICE_CONTEXT   DeviceContext
    );

NTSTATUS
DeviceWriteLegacyHardwareKey(
    _In_  PWSTR             PdoName,
    _In_  PWSTR             ComPort,
    _In_  WDFDEVICE         Device
    );

EVT_WDF_DEVICE_CONTEXT_CLEANUP  EvtDeviceCleanup;

ULONG
GetBaudRate(
    _In_  PDEVICE_CONTEXT   DeviceContext
    );

VOID
SetBaudRate(
    _In_  PDEVICE_CONTEXT   DeviceContext,
    _In_  ULONG             BaudRate
    );

ULONG *
GetModemControlRegisterPtr(
    _In_  PDEVICE_CONTEXT   DeviceContext
    );

ULONG *
GetFifoControlRegisterPtr(
    _In_  PDEVICE_CONTEXT   DeviceContext
    );

ULONG *
GetLineControlRegisterPtr(
    _In_  PDEVICE_CONTEXT   DeviceContext
    );

VOID
SetValidDataMask(
    _In_  PDEVICE_CONTEXT   DeviceContext,
    _In_  UCHAR             Mask
    );

VOID
SetTimeouts(
    _In_  PDEVICE_CONTEXT   DeviceContext,
    _In_  SERIAL_TIMEOUTS   Timeouts
    );

VOID
GetTimeouts(
    _In_  PDEVICE_CONTEXT   DeviceContext,
    _Out_ SERIAL_TIMEOUTS   *Timeouts
    );