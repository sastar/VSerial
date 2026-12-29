/*++

Copyright (C) VSerial Project, All Rights Reserved.

Module Name:

    pair.c

Abstract:

    This module implements the paired virtual serial port channel manager,
    cross-link buffer mapping, and Null-Modem control signal interconnect.

Environment:

    Windows Driver Framework (UMDF 2.0)

--*/

#include "internal.h"

// 全局配对管理器单例结构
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
    _In_ ULONG           PairRole
    )
{
    PSERIAL_PAIR_CHANNEL channel = NULL;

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
        InitializeSRWLock(&channel->Lock);

        RingBufferInitialize(
            &channel->BufferAtoB,
            channel->RawBufferAtoB,
            sizeof(channel->RawBufferAtoB)
        );

        RingBufferInitialize(
            &channel->BufferBtoA,
            channel->RawBufferBtoA,
            sizeof(channel->RawBufferBtoA)
        );

        channel->Next = g_PairManager.ChannelListHead;
        g_PairManager.ChannelListHead = channel;
    }

    // 绑定设备角色
    AcquireSRWLockExclusive(&channel->Lock);
    if (PairRole == PAIR_ROLE_A) {
        channel->DeviceA = DeviceContext;
    } else {
        channel->DeviceB = DeviceContext;
    }

    DeviceContext->PairId = PairId;
    DeviceContext->PairRole = PairRole;
    DeviceContext->PairChannel = channel;

    // 默认调制解调器状态初始化：成对连接时双方默认接通（CTS/DSR/DCD）
    DeviceContext->ModemStatus = SERIAL_CTS_STATE | SERIAL_DSR_STATE | SERIAL_DCD_STATE;

    ReleaseSRWLockExclusive(&channel->Lock);
    ReleaseSRWLockExclusive(&g_PairManager.Lock);

    Trace(TRACE_LEVEL_INFO, "PairManager: Registered Device 0x%p to PairId %lu Role %lu",
          DeviceContext, PairId, PairRole);

    return STATUS_SUCCESS;
}

VOID
PairManager_UnregisterDevice(
    _In_ PDEVICE_CONTEXT DeviceContext
    )
{
    PSERIAL_PAIR_CHANNEL channel;

    if (DeviceContext == NULL || DeviceContext->PairChannel == NULL) {
        return;
    }

    channel = DeviceContext->PairChannel;

    AcquireSRWLockExclusive(&g_PairManager.Lock);
    AcquireSRWLockExclusive(&channel->Lock);

    if (DeviceContext->PairRole == PAIR_ROLE_A) {
        channel->DeviceA = NULL;
    } else {
        channel->DeviceB = NULL;
    }
    DeviceContext->PairChannel = NULL;

    ReleaseSRWLockExclusive(&channel->Lock);

    // 若两端均已解绑，则销毁通道
    if (channel->DeviceA == NULL && channel->DeviceB == NULL) {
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

struct _DEVICE_CONTEXT *
PairManager_GetPeerDevice(
    _In_ PDEVICE_CONTEXT DeviceContext
    )
{
    PSERIAL_PAIR_CHANNEL channel;
    struct _DEVICE_CONTEXT *peer = NULL;

    if (DeviceContext == NULL || DeviceContext->PairChannel == NULL) {
        return NULL;
    }

    channel = DeviceContext->PairChannel;
    AcquireSRWLockShared(&channel->Lock);

    if (DeviceContext->PairRole == PAIR_ROLE_A) {
        peer = channel->DeviceB;
    } else {
        peer = channel->DeviceA;
    }

    ReleaseSRWLockShared(&channel->Lock);
    return peer;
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
PairChannel_GetTxBuffer(
    _In_ PDEVICE_CONTEXT DeviceContext
    )
{
    PSERIAL_PAIR_CHANNEL channel = DeviceContext->PairChannel;
    if (channel == NULL) {
        return NULL;
    }

    if (DeviceContext->PairRole == PAIR_ROLE_A) {
        return &channel->BufferAtoB;
    } else {
        return &channel->BufferBtoA;
    }
}

PRING_BUFFER
PairChannel_GetRxBuffer(
    _In_ PDEVICE_CONTEXT DeviceContext
    )
{
    PSERIAL_PAIR_CHANNEL channel = DeviceContext->PairChannel;
    if (channel == NULL) {
        return NULL;
    }

    if (DeviceContext->PairRole == PAIR_ROLE_A) {
        return &channel->BufferBtoA;
    } else {
        return &channel->BufferAtoB;
    }
}

VOID
PairChannel_UpdateModemLinesLocked(
    _In_ PDEVICE_CONTEXT SourceDevice
    )
{
    PSERIAL_PAIR_CHANNEL channel = SourceDevice->PairChannel;
    PDEVICE_CONTEXT peerDevice;
    ULONG effectiveControl;
    ULONG oldStatus;
    ULONG eventMask = 0;

    if (channel == NULL) {
        return;
    }

    // 结合软件设置的 MCR、握手模式与高水位自动流控拉低标志，计算实际生效的控制线输出
    ULONG rtsMode = SourceDevice->HandFlow.FlowReplace & SERIAL_RTS_MASK;
    ULONG dtrMode = SourceDevice->HandFlow.ControlHandShake & SERIAL_DTR_MASK;

    effectiveControl = SourceDevice->ModemControlRegister;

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

    if (SourceDevice->PairRole == PAIR_ROLE_A) {
        channel->ModemControlA = effectiveControl;
        peerDevice = channel->DeviceB;
    } else {
        channel->ModemControlB = effectiveControl;
        peerDevice = channel->DeviceA;
    }

    if (peerDevice != NULL) {
        oldStatus = peerDevice->ModemStatus;

        // Null-Modem 交叉映射逻辑：
        // 1. 本端 RTS 对应对端 CTS
        if (effectiveControl & SERIAL_MCR_RTS) {
            peerDevice->ModemStatus |= SERIAL_CTS_STATE;
        } else {
            peerDevice->ModemStatus &= ~SERIAL_CTS_STATE;
        }
        if ((oldStatus ^ peerDevice->ModemStatus) & SERIAL_CTS_STATE) {
            eventMask |= SERIAL_EV_CTS;
        }

        // 2. 本端 DTR 对应对端 DSR 与 DCD (RLSD)
        if (effectiveControl & SERIAL_MCR_DTR) {
            peerDevice->ModemStatus |= (SERIAL_DSR_STATE | SERIAL_DCD_STATE);
        } else {
            peerDevice->ModemStatus &= ~(SERIAL_DSR_STATE | SERIAL_DCD_STATE);
        }
        if ((oldStatus ^ peerDevice->ModemStatus) & SERIAL_DSR_STATE) {
            eventMask |= SERIAL_EV_DSR;
        }
        if ((oldStatus ^ peerDevice->ModemStatus) & SERIAL_DCD_STATE) {
            eventMask |= SERIAL_EV_RLSD;
        }

        // 仅在信号实际变化时通知对端事件等待队列
        if (eventMask != 0) {
            PairChannel_NotifyEvent(peerDevice, eventMask);
        }
    }
}

VOID
PairChannel_UpdateModemLines(
    _In_ PDEVICE_CONTEXT SourceDevice,
    _In_ ULONG           NewModemControl
    )
{
    PSERIAL_PAIR_CHANNEL channel = SourceDevice->PairChannel;
    PDEVICE_CONTEXT peerDevice;

    if (channel == NULL) {
        return;
    }

    AcquireSRWLockExclusive(&channel->Lock);

    SourceDevice->ModemControlRegister = NewModemControl;
    PairChannel_UpdateModemLinesLocked(SourceDevice);

    peerDevice = (SourceDevice->PairRole == PAIR_ROLE_A) ? channel->DeviceB : channel->DeviceA;
    if (peerDevice != NULL) {
        // 对端 CTS/DSR/DCD 恢复为高时，立即唤醒其因流控挂起的写请求
        QueueResumePendingWritesLocked(peerDevice);
    }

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
