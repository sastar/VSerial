/*++

Copyright (C) VSerial Project, All Rights Reserved.

Module Name:

    pair.c

Abstract:

    This module implements the general multi-port virtual serial channel
    router and Null-Modem control signal aggregation across Pair, Loopback,
    Split, Join, and Bundle topologies.

Environment:

    Windows Driver Framework (UMDF 2.0)

--*/

#include "internal.h"

// 全局通道管理器单例结构
typedef struct _PAIR_MANAGER {
    SRWLOCK                 Lock;
    PSERIAL_PAIR_CHANNEL    ChannelListHead;
    BOOLEAN                 Initialized;
} PAIR_MANAGER, *PPAIR_MANAGER;

static PAIR_MANAGER g_PairManager = {
    SRWLOCK_INIT,
    NULL,
    FALSE
};

static
BOOLEAN
IsRouteTargetLocked(
    _In_ PDEVICE_CONTEXT SourceDevice,
    _In_ PDEVICE_CONTEXT CandidateDevice,
    _In_ ULONG           ChannelType
    )
{
    if (SourceDevice == NULL || CandidateDevice == NULL) {
        return FALSE;
    }

    switch (ChannelType) {
    case CHANNEL_TYPE_LOOPBACK:
        return (CandidateDevice == SourceDevice);

    case CHANNEL_TYPE_SPLIT:
    case CHANNEL_TYPE_JOIN:
        // Role A 集合与 Role B 集合之间双向互通（1->N 或 N->1）
        if (SourceDevice->PairRole == PAIR_ROLE_A) {
            return (CandidateDevice->PairRole != PAIR_ROLE_A);
        }
        return (CandidateDevice->PairRole == PAIR_ROLE_A);

    case CHANNEL_TYPE_BUNDLE:
        // 总线模式：除自身外广播至所有在线成员
        return (CandidateDevice != SourceDevice);

    case CHANNEL_TYPE_PAIR:
    default:
        // 成对直连模式：仅发给不同角色的另一端
        return (CandidateDevice != SourceDevice && CandidateDevice->PairRole != SourceDevice->PairRole);
    }
}

static
ULONG
ComputeEffectiveModemControl(
    _In_ PDEVICE_CONTEXT SourceDevice
    )
{
    ULONG rtsMode = SourceDevice->HandFlow.FlowReplace & SERIAL_RTS_MASK;
    ULONG dtrMode = SourceDevice->HandFlow.ControlHandShake & SERIAL_DTR_MASK;
    ULONG effectiveControl = SourceDevice->ModemControlRegister;

    if (rtsMode == SERIAL_RTS_HANDSHAKE) {
        if (SourceDevice->AutoRtsDeasserted) {
            effectiveControl &= ~SERIAL_MCR_RTS;
        } else {
            effectiveControl |= SERIAL_MCR_RTS;
        }
    } else if (SourceDevice->AutoRtsDeasserted) {
        effectiveControl &= ~SERIAL_MCR_RTS;
    }

    if (dtrMode == SERIAL_DTR_HANDSHAKE) {
        if (SourceDevice->AutoDtrDeasserted) {
            effectiveControl &= ~SERIAL_MCR_DTR;
        } else {
            effectiveControl |= SERIAL_MCR_DTR;
        }
    } else if (SourceDevice->AutoDtrDeasserted) {
        effectiveControl &= ~SERIAL_MCR_DTR;
    }

    return effectiveControl;
}

VOID
PairManager_Initialize(
    VOID
    )
{
    if (!g_PairManager.Initialized) {
        InitializeSRWLock(&g_PairManager.Lock);
        g_PairManager.ChannelListHead = NULL;
        g_PairManager.Initialized = TRUE;
    }
}

VOID
PairManager_Cleanup(
    VOID
    )
{
    PSERIAL_PAIR_CHANNEL channel;
    PSERIAL_PAIR_CHANNEL next;

    AcquireSRWLockExclusive(&g_PairManager.Lock);
    channel = g_PairManager.ChannelListHead;
    while (channel != NULL) {
        next = channel->Next;
        HeapFree(GetProcessHeap(), 0, channel);
        channel = next;
    }
    g_PairManager.ChannelListHead = NULL;
    g_PairManager.Initialized = FALSE;
    ReleaseSRWLockExclusive(&g_PairManager.Lock);
}

NTSTATUS
PairManager_RegisterDevice(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ ULONG           PairId,
    _In_ ULONG           PairRole,
    _In_ ULONG           ChannelType
    )
{
    PSERIAL_PAIR_CHANNEL channel = NULL;
    ULONG i;
    BOOLEAN exists = FALSE;

    PairManager_Initialize();

    AcquireSRWLockExclusive(&g_PairManager.Lock);

    // 查找是否已存在相同 PairId 的通道
    for (channel = g_PairManager.ChannelListHead; channel != NULL; channel = channel->Next) {
        if (channel->PairId == PairId) {
            break;
        }
    }

    // 若不存在，则创建并初始化新通道
    if (channel == NULL) {
        channel = (PSERIAL_PAIR_CHANNEL)HeapAlloc(
            GetProcessHeap(),
            HEAP_ZERO_MEMORY,
            sizeof(SERIAL_PAIR_CHANNEL)
        );

        if (channel == NULL) {
            ReleaseSRWLockExclusive(&g_PairManager.Lock);
            Trace(TRACE_LEVEL_ERROR, "Error: Failed to allocate SERIAL_PAIR_CHANNEL");
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        channel->PairId = PairId;
        channel->ChannelType = ChannelType;
        InitializeSRWLock(&channel->Lock);

        channel->Next = g_PairManager.ChannelListHead;
        g_PairManager.ChannelListHead = channel;
    }

    AcquireSRWLockExclusive(&channel->Lock);

    // 防止同一设备重复登记
    for (i = 0; i < channel->MemberCount; i++) {
        if (channel->Members[i] == DeviceContext) {
            exists = TRUE;
            break;
        }
    }

    if (!exists) {
        if (channel->MemberCount >= MAX_CHANNEL_MEMBERS) {
            ReleaseSRWLockExclusive(&channel->Lock);
            ReleaseSRWLockExclusive(&g_PairManager.Lock);
            Trace(TRACE_LEVEL_ERROR, "Error: Channel PairId %lu reached max member limit %lu",
                  PairId, (ULONG)MAX_CHANNEL_MEMBERS);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        channel->Members[channel->MemberCount++] = DeviceContext;
    }

    // 首个成员决定通道类型；若已有成员则以通道记录的为准保持一致
    if (channel->MemberCount == 1) {
        channel->ChannelType = ChannelType;
    }

    DeviceContext->PairId = PairId;
    DeviceContext->PairRole = PairRole;
    DeviceContext->ChannelType = channel->ChannelType;
    DeviceContext->PairChannel = channel;
    DeviceContext->EffectiveModemControl = ComputeEffectiveModemControl(DeviceContext);

    // 默认调制解调器状态初始化：默认接通（CTS/DSR/DCD）
    DeviceContext->ModemStatus = SERIAL_CTS_STATE | SERIAL_DSR_STATE | SERIAL_DCD_STATE;

    // 成员上线后同步刷新控制线聚合状态
    PairChannel_UpdateModemLinesLocked(DeviceContext);

    ReleaseSRWLockExclusive(&channel->Lock);
    ReleaseSRWLockExclusive(&g_PairManager.Lock);

    Trace(TRACE_LEVEL_INFO,
          "PairManager: Registered Device 0x%p to PairId %lu Role %lu Type %lu (Members=%lu)",
          DeviceContext, PairId, PairRole, channel->ChannelType, channel->MemberCount);

    return STATUS_SUCCESS;
}

VOID
PairManager_UnregisterDevice(
    _In_ PDEVICE_CONTEXT DeviceContext
    )
{
    PSERIAL_PAIR_CHANNEL channel;
    ULONG i;
    ULONG j;
    BOOLEAN empty;

    if (DeviceContext == NULL || DeviceContext->PairChannel == NULL) {
        return;
    }

    channel = DeviceContext->PairChannel;

    AcquireSRWLockExclusive(&g_PairManager.Lock);
    AcquireSRWLockExclusive(&channel->Lock);

    for (i = 0; i < channel->MemberCount; i++) {
        if (channel->Members[i] == DeviceContext) {
            for (j = i + 1; j < channel->MemberCount; j++) {
                channel->Members[j - 1] = channel->Members[j];
            }
            channel->Members[channel->MemberCount - 1] = NULL;
            channel->MemberCount--;
            break;
        }
    }

    DeviceContext->PairChannel = NULL;
    empty = (channel->MemberCount == 0);

    ReleaseSRWLockExclusive(&channel->Lock);

    // 若通道内已无成员，则从链表摘除并释放
    if (empty) {
        PSERIAL_PAIR_CHANNEL curr = g_PairManager.ChannelListHead;
        PSERIAL_PAIR_CHANNEL prev = NULL;

        while (curr != NULL) {
            if (curr == channel) {
                if (prev == NULL) {
                    g_PairManager.ChannelListHead = curr->Next;
                } else {
                    prev->Next = curr->Next;
                }
                break;
            }
            prev = curr;
            curr = curr->Next;
        }

        ReleaseSRWLockExclusive(&g_PairManager.Lock);
        HeapFree(GetProcessHeap(), 0, channel);
        Trace(TRACE_LEVEL_INFO, "PairManager: Channel for PairId %lu destroyed", DeviceContext->PairId);
        return;
    }

    ReleaseSRWLockExclusive(&g_PairManager.Lock);
}

VOID
PairChannel_Lock(
    _In_ PSERIAL_PAIR_CHANNEL Channel
    )
{
    AcquireSRWLockExclusive(&Channel->Lock);
}

VOID
PairChannel_Unlock(
    _In_ PSERIAL_PAIR_CHANNEL Channel
    )
{
    ReleaseSRWLockExclusive(&Channel->Lock);
}

PRING_BUFFER
PairChannel_GetRxBuffer(
    _In_ PDEVICE_CONTEXT DeviceContext
    )
{
    if (DeviceContext == NULL || DeviceContext->RxRawBuffer == NULL) {
        return NULL;
    }

    return &DeviceContext->RxBuffer;
}

ULONG
PairChannel_GetTargetsLocked(
    _In_  PDEVICE_CONTEXT   SourceDevice,
    _Out_ PDEVICE_CONTEXT  *Targets,
    _In_  ULONG             MaxTargets
    )
{
    PSERIAL_PAIR_CHANNEL channel;
    ULONG count = 0;
    ULONG i;

    if (SourceDevice == NULL || Targets == NULL || MaxTargets == 0) {
        return 0;
    }

    channel = SourceDevice->PairChannel;
    if (channel == NULL) {
        return 0;
    }

    for (i = 0; i < channel->MemberCount && count < MaxTargets; i++) {
        PDEVICE_CONTEXT candidate = channel->Members[i];
        if (IsRouteTargetLocked(SourceDevice, candidate, channel->ChannelType)) {
            Targets[count++] = candidate;
        }
    }

    return count;
}

VOID
PairChannel_UpdateModemLinesLocked(
    _In_ PDEVICE_CONTEXT SourceDevice
    )
{
    PSERIAL_PAIR_CHANNEL channel;
    PDEVICE_CONTEXT targets[MAX_CHANNEL_MEMBERS];
    ULONG targetCount;
    ULONG i;
    ULONG j;

    if (SourceDevice == NULL || SourceDevice->PairChannel == NULL) {
        return;
    }

    channel = SourceDevice->PairChannel;
    SourceDevice->EffectiveModemControl = ComputeEffectiveModemControl(SourceDevice);

    targetCount = PairChannel_GetTargetsLocked(SourceDevice, targets, MAX_CHANNEL_MEMBERS);
    for (i = 0; i < targetCount; i++) {
        PDEVICE_CONTEXT target = targets[i];
        ULONG combinedControl = 0;
        ULONG oldStatus = target->ModemStatus;
        ULONG eventMask = 0;

        // 聚合所有会向 target 发送数据的上游成员控制线（OR 语义）
        for (j = 0; j < channel->MemberCount; j++) {
            PDEVICE_CONTEXT src = channel->Members[j];
            if (IsRouteTargetLocked(src, target, channel->ChannelType)) {
                combinedControl |= src->EffectiveModemControl;
            }
        }

        // Null-Modem 交叉映射逻辑：
        // 1. 上游 RTS 对应本端 CTS
        if (combinedControl & SERIAL_MCR_RTS) {
            target->ModemStatus |= SERIAL_CTS_STATE;
        } else {
            target->ModemStatus &= ~SERIAL_CTS_STATE;
        }
        if ((oldStatus ^ target->ModemStatus) & SERIAL_CTS_STATE) {
            eventMask |= SERIAL_EV_CTS;
        }

        // 2. 上游 DTR 对应本端 DSR 与 DCD (RLSD)
        if (combinedControl & SERIAL_MCR_DTR) {
            target->ModemStatus |= (SERIAL_DSR_STATE | SERIAL_DCD_STATE);
        } else {
            target->ModemStatus &= ~(SERIAL_DSR_STATE | SERIAL_DCD_STATE);
        }
        if ((oldStatus ^ target->ModemStatus) & SERIAL_DSR_STATE) {
            eventMask |= SERIAL_EV_DSR;
        }
        if ((oldStatus ^ target->ModemStatus) & SERIAL_DCD_STATE) {
            eventMask |= SERIAL_EV_RLSD;
        }

        if (eventMask != 0) {
            PairChannel_NotifyEvent(target, eventMask);
        }
    }
}

VOID
PairChannel_UpdateModemLines(
    _In_ PDEVICE_CONTEXT SourceDevice,
    _In_ ULONG           NewModemControl
    )
{
    PSERIAL_PAIR_CHANNEL channel;

    if (SourceDevice == NULL || SourceDevice->PairChannel == NULL) {
        return;
    }

    channel = SourceDevice->PairChannel;
    AcquireSRWLockExclusive(&channel->Lock);

    SourceDevice->ModemControlRegister = NewModemControl;
    PairChannel_UpdateModemLinesLocked(SourceDevice);

    // 控制线变化后统一尝试唤醒通道内因流控挂起的写请求
    QueueResumePendingWritesLocked(SourceDevice);

    ReleaseSRWLockExclusive(&channel->Lock);
}

VOID
PairChannel_NotifyEvent(
    _In_ PDEVICE_CONTEXT TargetDevice,
    _In_ ULONG           EventBit
    )
{
    if (TargetDevice == NULL || EventBit == 0) {
        return;
    }

    // 若目标设备设置了对应事件掩码监听，则唤醒等待请求或记入历史事件
    if (TargetDevice->WaitMaskQueue != NULL && (TargetDevice->WaitMask & EventBit)) {
        WDFREQUEST pendingRequest;
        NTSTATUS status = WdfIoQueueRetrieveNextRequest(TargetDevice->WaitMaskQueue, &pendingRequest);
        if (NT_SUCCESS(status)) {
            ULONG triggeredEvents = TargetDevice->WaitMask & EventBit;
            RequestCopyFromBuffer(pendingRequest, &triggeredEvents, sizeof(ULONG));
            WdfRequestComplete(pendingRequest, STATUS_SUCCESS);
        } else {
            TargetDevice->HistoryEvents |= (TargetDevice->WaitMask & EventBit);
        }
    }
}

VOID
PairChannel_NotifyRxChar(
    _In_ PDEVICE_CONTEXT TargetDevice
    )
{
    PairChannel_NotifyEvent(TargetDevice, SERIAL_EV_RXCHAR);
}
