/*++

Copyright (C) VSerial Project, All Rights Reserved.

Module Name:

    pair.h

Abstract:

    This module defines the interfaces and data structures for the
    general multi-port virtual serial channel router supporting
    Pair (1<->1), Loopback, Split (1->N), Join (N->1), and Bundle (N<->N).

Environment:

    Windows Driver Framework (UMDF 2.0)

--*/

#pragma once

#include <windows.h>
#include "ringbuffer.h"

// 前向声明设备上下文结构体
struct _DEVICE_CONTEXT;

// 每个虚拟端口独立接收环形缓冲区大小（128KB，确保完整容纳64KB及以上突发数据包）
#define PAIR_BUFFER_SIZE        (128 * 1024)

// 配对角色定义
#define PAIR_ROLE_A             0
#define PAIR_ROLE_B             1

// 通用通道拓扑类型定义
#define CHANNEL_TYPE_PAIR       0   // 1 <-> 1 成对直连
#define CHANNEL_TYPE_LOOPBACK   1   // 单端口自环
#define CHANNEL_TYPE_SPLIT      2   // 1 -> N 分流（主端口 A 与多个副端口 B 双向通信）
#define CHANNEL_TYPE_JOIN       3   // N -> 1 汇聚（多个源端口 A 与主端口 B 双向通信）
#define CHANNEL_TYPE_BUNDLE     4   // N <-> N 全互联总线

// 单通道最大成员端口数
#define MAX_CHANNEL_MEMBERS     16

// 通用多端口虚拟通道结构体
typedef struct _SERIAL_PAIR_CHANNEL {
    ULONG                       PairId;                         // 通道标识（沿用 PairId 字段名以兼容既有注册表）
    ULONG                       ChannelType;                    // 通道拓扑类型 (CHANNEL_TYPE_*)
    SRWLOCK                     Lock;                           // 通道互斥锁

    struct _DEVICE_CONTEXT      *Members[MAX_CHANNEL_MEMBERS];  // 通道内全部成员设备指针
    ULONG                       MemberCount;                    // 当前在线成员数量

    // 防止锁内唤醒写队列时产生互递归
    BOOLEAN                     ResumingWrites;

    struct _SERIAL_PAIR_CHANNEL *Next;                          // 全局管理器链表下一节点
} SERIAL_PAIR_CHANNEL, *PSERIAL_PAIR_CHANNEL;

// 全局通道管理器接口
VOID
PairManager_Initialize(
    VOID
    );

VOID
PairManager_Cleanup(
    VOID
    );

NTSTATUS
PairManager_RegisterDevice(
    _In_ struct _DEVICE_CONTEXT *DeviceContext,
    _In_ ULONG                  PairId,
    _In_ ULONG                  PairRole,
    _In_ ULONG                  ChannelType
    );

VOID
PairManager_UnregisterDevice(
    _In_ struct _DEVICE_CONTEXT *DeviceContext
    );

VOID
PairChannel_Lock(
    _In_ PSERIAL_PAIR_CHANNEL   Channel
    );

VOID
PairChannel_Unlock(
    _In_ PSERIAL_PAIR_CHANNEL   Channel
    );

PRING_BUFFER
PairChannel_GetRxBuffer(
    _In_ struct _DEVICE_CONTEXT *DeviceContext
    );

ULONG
PairChannel_GetTargetsLocked(
    _In_  struct _DEVICE_CONTEXT  *SourceDevice,
    _Out_ struct _DEVICE_CONTEXT **Targets,
    _In_  ULONG                    MaxTargets
    );

VOID
PairChannel_UpdateModemLinesLocked(
    _In_ struct _DEVICE_CONTEXT *SourceDevice
    );

VOID
PairChannel_UpdateModemLines(
    _In_ struct _DEVICE_CONTEXT *SourceDevice,
    _In_ ULONG                  NewModemControl
    );

VOID
PairChannel_NotifyEvent(
    _In_ struct _DEVICE_CONTEXT *TargetDevice,
    _In_ ULONG                  EventBit
    );

VOID
PairChannel_NotifyRxChar(
    _In_ struct _DEVICE_CONTEXT *TargetDevice
    );
