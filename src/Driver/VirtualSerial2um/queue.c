/*++

Copyright (C) VSerial Project, All Rights Reserved.

Module Name:

    queue.c

Abstract:

    This file implements the I/O queue interface for paired virtual serial ports,
    including cross-device read/write, Null-Modem signal interlocking, and wait-on-mask events.

Environment:

    Windows Driver Framework (UMDF 2.0)

--*/

#include "internal.h"

VOID
EvtIoCanceledOnQueue(
    _In_  WDFQUEUE   Queue,
    _In_  WDFREQUEST Request
    )
{
    UNREFERENCED_PARAMETER(Queue);
    Trace(TRACE_LEVEL_INFO, "EvtIoCanceledOnQueue: Request 0x%p safely canceled", Request);
    WdfRequestComplete(Request, STATUS_CANCELLED);
}

VOID
EvtReadTimeoutTimer(
    _In_  WDFTIMER   Timer
    )
{
    WDFDEVICE       device = (WDFDEVICE)WdfTimerGetParentObject(Timer);
    PDEVICE_CONTEXT deviceContext = GetDeviceContext(device);
    WDFREQUEST      pendingRead;

    // 读超时触发时取出挂起的读请求，并以 STATUS_TIMEOUT 完成
    if (deviceContext->ReadQueue != NULL) {
        NTSTATUS status = WdfIoQueueRetrieveNextRequest(deviceContext->ReadQueue, &pendingRead);
        if (NT_SUCCESS(status)) {
            WdfRequestCompleteWithInformation(pendingRead, STATUS_TIMEOUT, 0);
        }
    }
}

static
BOOLEAN
IsMonitorRequest(
    _In_  WDFREQUEST Request
    )
{
    WDFFILEOBJECT fileObject = WdfRequestGetFileObject(Request);
    if (fileObject == NULL) {
        return FALSE;
    }
    return GetFileContext(fileObject)->IsMonitor;
}

static
VOID
FillPortMetricsLocked(
    _In_  PDEVICE_CONTEXT       DeviceContext,
    _Out_ PVSERIAL_PORT_METRICS Metrics
    )
{
    PRING_BUFFER rxBuffer = NULL;
    size_t rxUsed = 0;
    ULONG pendingWrites = 0;
    ULONG lineControlSnapshot;
    ULONG rtsMode;
    ULONG dtrMode;
    ULONG modemControl = 0;

    RtlZeroMemory(Metrics, sizeof(*Metrics));
    Metrics->StructSize = sizeof(*Metrics);
    Metrics->IsOpen = (InterlockedCompareExchange(&DeviceContext->IsOpen, 0, 0) != 0) ? 1 : 0;
    Metrics->BaudRate = DeviceContext->BaudRate;
    Metrics->EmulateBaudRate = DeviceContext->EmulateBaudRate ? 1 : 0;

    lineControlSnapshot = ReadNoFence((LONG *)&DeviceContext->LineControlRegister);
    Metrics->IsBreakOn = (lineControlSnapshot & SERIAL_LCR_BREAK) ? 1 : 0;

    // 解析数据位
    switch (lineControlSnapshot & SERIAL_DATA_MASK) {
    case SERIAL_5_DATA: Metrics->WordLength = 5; break;
    case SERIAL_6_DATA: Metrics->WordLength = 6; break;
    case SERIAL_7_DATA: Metrics->WordLength = 7; break;
    default:            Metrics->WordLength = 8; break;
    }

    // 解析校验位
    switch (lineControlSnapshot & SERIAL_PARITY_MASK) {
    case SERIAL_ODD_PARITY:   Metrics->Parity = ODD_PARITY; break;
    case SERIAL_EVEN_PARITY:  Metrics->Parity = EVEN_PARITY; break;
    case SERIAL_MARK_PARITY:  Metrics->Parity = MARK_PARITY; break;
    case SERIAL_SPACE_PARITY: Metrics->Parity = SPACE_PARITY; break;
    default:                  Metrics->Parity = NO_PARITY; break;
    }

    // 解析停止位
    if (lineControlSnapshot & SERIAL_2_STOP) {
        Metrics->StopBits = (Metrics->WordLength == 5) ? STOP_BITS_1_5 : STOP_BITS_2;
    } else {
        Metrics->StopBits = STOP_BIT_1;
    }

    // 计算有效控制线输出电平
    rtsMode = DeviceContext->HandFlow.FlowReplace & SERIAL_RTS_MASK;
    dtrMode = DeviceContext->HandFlow.ControlHandShake & SERIAL_DTR_MASK;
    if ((rtsMode == SERIAL_RTS_HANDSHAKE && !DeviceContext->AutoRtsDeasserted) ||
        (rtsMode != SERIAL_RTS_HANDSHAKE && (DeviceContext->ModemControlRegister & SERIAL_MCR_RTS) && !DeviceContext->AutoRtsDeasserted)) {
        modemControl |= SERIAL_MCR_RTS;
    }
    if ((dtrMode == SERIAL_DTR_HANDSHAKE && !DeviceContext->AutoDtrDeasserted) ||
        (dtrMode != SERIAL_DTR_HANDSHAKE && (DeviceContext->ModemControlRegister & SERIAL_MCR_DTR) && !DeviceContext->AutoDtrDeasserted)) {
        modemControl |= SERIAL_MCR_DTR;
    }

    Metrics->ModemControl = modemControl;
    Metrics->ModemStatus = DeviceContext->ModemStatus;
    Metrics->HoldReasons = QueueGetTxHoldReasonsLocked(DeviceContext);
    Metrics->RxBytesTotal = (ULONGLONG)InterlockedCompareExchange64((volatile LONG64 *)&DeviceContext->RxBytesTotal, 0, 0);
    Metrics->TxBytesTotal = (ULONGLONG)InterlockedCompareExchange64((volatile LONG64 *)&DeviceContext->TxBytesTotal, 0, 0);

    if (DeviceContext->PairChannel != NULL) {
        rxBuffer = PairChannel_GetRxBuffer(DeviceContext);
        if (rxBuffer != NULL) {
            RingBufferGetAvailableData(rxBuffer, &rxUsed);
        }
    }
    Metrics->RxQueueUsed = (ULONG)rxUsed;

    if (DeviceContext->WriteQueue != NULL) {
        WdfIoQueueGetState(DeviceContext->WriteQueue, &pendingWrites, NULL);
    }
    Metrics->PendingWrites = pendingWrites;
}

VOID
EvtBaudPaceTimer(
    _In_  WDFTIMER   Timer
    )
{
    WDFDEVICE            device = (WDFDEVICE)WdfTimerGetParentObject(Timer);
    PDEVICE_CONTEXT      deviceContext = GetDeviceContext(device);
    PSERIAL_PAIR_CHANNEL channel = deviceContext->PairChannel;
    ULONG                queueRequests = 0;

    if (channel != NULL) {
        PairChannel_Lock(channel);
        QueueResumePendingWritesLocked(deviceContext);
        if (deviceContext->WriteQueue != NULL) {
            WdfIoQueueGetState(deviceContext->WriteQueue, &queueRequests, NULL);
        }
        PairChannel_Unlock(channel);
    }

    // 若写队列已空或已关闭限速，停止周期定时器避免空转
    if (queueRequests == 0 || !deviceContext->EmulateBaudRate) {
        WdfTimerStop(Timer, FALSE);
    }
}

VOID
EvtWriteTimeoutTimer(
    _In_  WDFTIMER   Timer
    )
{
    WDFDEVICE       device = (WDFDEVICE)WdfTimerGetParentObject(Timer);
    PDEVICE_CONTEXT deviceContext = GetDeviceContext(device);
    WDFREQUEST      pendingWrite;

    // 写超时触发时取出队首挂起写请求，并按已写入字节数返回 STATUS_TIMEOUT
    if (deviceContext->WriteQueue != NULL) {
        NTSTATUS status = WdfIoQueueRetrieveNextRequest(deviceContext->WriteQueue, &pendingWrite);
        if (NT_SUCCESS(status)) {
            PREQUEST_CONTEXT reqCtx = GetRequestContext(pendingWrite);
            size_t bytesWritten = (reqCtx != NULL) ? reqCtx->BytesWritten : 0;
            WdfRequestCompleteWithInformation(pendingWrite, STATUS_TIMEOUT, bytesWritten);
        }
    }
}

ULONG
QueueGetTxHoldReasonsLocked(
    _In_  PDEVICE_CONTEXT   DeviceContext
    )
{
    ULONG holdReasons = 0;
    ULONG controlHandShake;
    ULONG flowReplace;

    if (DeviceContext == NULL) {
        return 0;
    }

    controlHandShake = DeviceContext->HandFlow.ControlHandShake;
    flowReplace = DeviceContext->HandFlow.FlowReplace;

    if ((controlHandShake & SERIAL_CTS_HANDSHAKE) &&
        !(DeviceContext->ModemStatus & SERIAL_CTS_STATE)) {
        holdReasons |= SERIAL_TX_WAITING_FOR_CTS;
    }

    if ((controlHandShake & SERIAL_DSR_HANDSHAKE) &&
        !(DeviceContext->ModemStatus & SERIAL_DSR_STATE)) {
        holdReasons |= SERIAL_TX_WAITING_FOR_DSR;
    }

    if ((controlHandShake & SERIAL_DCD_HANDSHAKE) &&
        !(DeviceContext->ModemStatus & SERIAL_DCD_STATE)) {
        holdReasons |= SERIAL_TX_WAITING_FOR_DCD;
    }

    if ((flowReplace & SERIAL_AUTO_TRANSMIT) && DeviceContext->TxHeldByXoff) {
        holdReasons |= SERIAL_TX_WAITING_FOR_XON;
    }

    if (DeviceContext->AutoXoffSent) {
        holdReasons |= SERIAL_TX_WAITING_XOFF_SENT;
    }

    if (ReadNoFence((LONG *)&DeviceContext->LineControlRegister) & SERIAL_LCR_BREAK) {
        holdReasons |= SERIAL_TX_WAITING_ON_BREAK;
    }

    return holdReasons;
}

VOID
QueueUpdateRxAutoFlowControlLocked(
    _In_  PDEVICE_CONTEXT   ReceiverDevice
    )
{
    PSERIAL_PAIR_CHANNEL channel;
    PRING_BUFFER rxBuffer;
    size_t freeSpace = 0;
    size_t usedData = 0;
    size_t xoffLimit;
    size_t xonLimit;
    BOOLEAN modemChanged = FALSE;
    BOOLEAN rtsHandshake;
    BOOLEAN dtrHandshake;
    BOOLEAN autoReceive;
    ULONG i;
    ULONG j;

    if (ReceiverDevice == NULL || ReceiverDevice->PairChannel == NULL) {
        return;
    }

    channel = ReceiverDevice->PairChannel;
    rxBuffer = PairChannel_GetRxBuffer(ReceiverDevice);
    if (rxBuffer == NULL) {
        return;
    }

    RingBufferGetAvailableSpace(rxBuffer, &freeSpace);
    RingBufferGetAvailableData(rxBuffer, &usedData);

    // 计算安全的 XOFF / XON 水位阈值
    if (ReceiverDevice->HandFlow.XoffLimit > 0 &&
        (size_t)ReceiverDevice->HandFlow.XoffLimit < PAIR_BUFFER_SIZE) {
        xoffLimit = (size_t)ReceiverDevice->HandFlow.XoffLimit;
    } else {
        xoffLimit = PAIR_BUFFER_SIZE / 4;
    }

    if (ReceiverDevice->HandFlow.XonLimit > 0 &&
        (size_t)ReceiverDevice->HandFlow.XonLimit < PAIR_BUFFER_SIZE) {
        xonLimit = (size_t)ReceiverDevice->HandFlow.XonLimit;
    } else {
        xonLimit = PAIR_BUFFER_SIZE / 2;
    }

    rtsHandshake = ((ReceiverDevice->HandFlow.FlowReplace & SERIAL_RTS_MASK) == SERIAL_RTS_HANDSHAKE);
    dtrHandshake = ((ReceiverDevice->HandFlow.ControlHandShake & SERIAL_DTR_MASK) == SERIAL_DTR_HANDSHAKE);
    autoReceive = ((ReceiverDevice->HandFlow.FlowReplace & SERIAL_AUTO_RECEIVE) != 0);

    // 若用户关闭了对应自动流控模式，立即释放之前的自动拉低/XOFF 标志
    if (!rtsHandshake && ReceiverDevice->AutoRtsDeasserted) {
        ReceiverDevice->AutoRtsDeasserted = FALSE;
        modemChanged = TRUE;
    }
    if (!dtrHandshake && ReceiverDevice->AutoDtrDeasserted) {
        ReceiverDevice->AutoDtrDeasserted = FALSE;
        modemChanged = TRUE;
    }
    if (!autoReceive && ReceiverDevice->AutoXoffSent) {
        ReceiverDevice->AutoXoffSent = FALSE;
        for (i = 0; i < channel->MemberCount; i++) {
            PDEVICE_CONTEXT src = channel->Members[i];
            PDEVICE_CONTEXT srcTargets[MAX_CHANNEL_MEMBERS];
            ULONG srcTargetCount = PairChannel_GetTargetsLocked(src, srcTargets, MAX_CHANNEL_MEMBERS);
            for (j = 0; j < srcTargetCount; j++) {
                if (srcTargets[j] == ReceiverDevice) {
                    src->TxHeldByXoff = FALSE;
                    break;
                }
            }
        }
    }

    if (freeSpace <= xoffLimit) {
        if (rtsHandshake && !ReceiverDevice->AutoRtsDeasserted) {
            ReceiverDevice->AutoRtsDeasserted = TRUE;
            modemChanged = TRUE;
        }
        if (dtrHandshake && !ReceiverDevice->AutoDtrDeasserted) {
            ReceiverDevice->AutoDtrDeasserted = TRUE;
            modemChanged = TRUE;
        }
        if (autoReceive && !ReceiverDevice->AutoXoffSent) {
            ReceiverDevice->AutoXoffSent = TRUE;
            for (i = 0; i < channel->MemberCount; i++) {
                PDEVICE_CONTEXT src = channel->Members[i];
                if ((src->HandFlow.FlowReplace & SERIAL_AUTO_TRANSMIT) != 0) {
                    PDEVICE_CONTEXT srcTargets[MAX_CHANNEL_MEMBERS];
                    ULONG srcTargetCount = PairChannel_GetTargetsLocked(src, srcTargets, MAX_CHANNEL_MEMBERS);
                    for (j = 0; j < srcTargetCount; j++) {
                        if (srcTargets[j] == ReceiverDevice) {
                            src->TxHeldByXoff = TRUE;
                            break;
                        }
                    }
                }
            }
        }
    } else if (usedData <= xonLimit) {
        if (ReceiverDevice->AutoRtsDeasserted) {
            ReceiverDevice->AutoRtsDeasserted = FALSE;
            modemChanged = TRUE;
        }
        if (ReceiverDevice->AutoDtrDeasserted) {
            ReceiverDevice->AutoDtrDeasserted = FALSE;
            modemChanged = TRUE;
        }
        if (ReceiverDevice->AutoXoffSent) {
            ReceiverDevice->AutoXoffSent = FALSE;
            for (i = 0; i < channel->MemberCount; i++) {
                PDEVICE_CONTEXT src = channel->Members[i];
                PDEVICE_CONTEXT srcTargets[MAX_CHANNEL_MEMBERS];
                ULONG srcTargetCount = PairChannel_GetTargetsLocked(src, srcTargets, MAX_CHANNEL_MEMBERS);
                for (j = 0; j < srcTargetCount; j++) {
                    if (srcTargets[j] == ReceiverDevice) {
                        src->TxHeldByXoff = FALSE;
                        break;
                    }
                }
            }
        }
    }

    if (modemChanged) {
        PairChannel_UpdateModemLinesLocked(ReceiverDevice);
    }
}

static
VOID
QueueWakePeerReadsLocked(
    _In_  PDEVICE_CONTEXT   PeerDevice,
    _In_  PRING_BUFFER      PeerRxBuffer
    )
{
    WDFREQUEST peerReadRequest;
    size_t availableData = 0;

    if (PeerDevice == NULL || PeerRxBuffer == NULL) {
        return;
    }

    for (;;) {
        RingBufferGetAvailableData(PeerRxBuffer, &availableData);
        if (availableData == 0) {
            break;
        }

        if (!NT_SUCCESS(WdfIoQueueRetrieveNextRequest(PeerDevice->ReadQueue, &peerReadRequest))) {
            break;
        }

        WDFMEMORY peerOutMemory;
        NTSTATUS memStatus = WdfRequestRetrieveOutputMemory(peerReadRequest, &peerOutMemory);
        if (NT_SUCCESS(memStatus)) {
            size_t reqBufSize = 0;
            PVOID pPeerBuf = WdfMemoryGetBuffer(peerOutMemory, &reqBufSize);
            size_t bytesCopied = 0;

            RingBufferRead(PeerRxBuffer, (BYTE*)pPeerBuf, reqBufSize, &bytesCopied);
            InterlockedExchangeAdd64((volatile LONG64 *)&PeerDevice->RxBytesTotal, (LONG64)bytesCopied);
            WdfRequestCompleteWithInformation(peerReadRequest, STATUS_SUCCESS, bytesCopied);

            // 已唤醒对端读请求，立即停止其超时定时器
            if (PeerDevice->ReadTimeoutTimer != NULL) {
                WdfTimerStop(PeerDevice->ReadTimeoutTimer, FALSE);
            }
        } else {
            WdfRequestComplete(peerReadRequest, memStatus);
        }
    }

    PairChannel_NotifyRxChar(PeerDevice);
}

static
size_t
QueueComputeBaudAllowedBytesLocked(
    _In_  PDEVICE_CONTEXT   SourceDevice,
    _Out_ BOOLEAN          *HasLimit
    )
{
    ULONGLONG nowMs;
    ULONGLONG maxBits;

    *HasLimit = FALSE;
    if (!SourceDevice->EmulateBaudRate || SourceDevice->BaudRate == 0) {
        return MAXSIZE_T;
    }

    *HasLimit = TRUE;
    nowMs = GetTickCount64();
    maxBits = ((ULONGLONG)SourceDevice->BaudRate > 6400ULL)
        ? (ULONGLONG)SourceDevice->BaudRate
        : 6400ULL;

    if (SourceDevice->LastPaceTickMs == 0 || nowMs < SourceDevice->LastPaceTickMs) {
        SourceDevice->LastPaceTickMs = nowMs;
    } else {
        ULONGLONG elapsedMs = nowMs - SourceDevice->LastPaceTickMs;
        if (elapsedMs > 0) {
            ULONGLONG addBits = ((ULONGLONG)SourceDevice->BaudRate * elapsedMs) / 1000ULL;
            if (addBits > 0) {
                SourceDevice->LastPaceTickMs = nowMs;
                if (SourceDevice->TxBitBudget + addBits > maxBits) {
                    SourceDevice->TxBitBudget = maxBits;
                } else {
                    SourceDevice->TxBitBudget += addBits;
                }
            }
        }
    }

    return (size_t)(SourceDevice->TxBitBudget / 10ULL);
}

static
VOID
QueueConsumeBaudBudgetLocked(
    _In_ PDEVICE_CONTEXT    SourceDevice,
    _In_ size_t             BytesSent
    )
{
    if (SourceDevice->EmulateBaudRate && SourceDevice->BaudRate > 0 && BytesSent > 0) {
        ULONGLONG costBits = (ULONGLONG)BytesSent * 10ULL;
        if (costBits >= SourceDevice->TxBitBudget) {
            SourceDevice->TxBitBudget = 0;
        } else {
            SourceDevice->TxBitBudget -= costBits;
        }
    }
}

static
VOID
QueueWriteBytesToSingleTargetLocked(
    _In_  PDEVICE_CONTEXT   TargetDevice,
    _In_  PUCHAR            Data,
    _In_  size_t            DataLength,
    _In_  BOOLEAN           AllowPartial,
    _Out_ size_t           *BytesConsumed
    )
{
    PRING_BUFFER rxBuffer = PairChannel_GetRxBuffer(TargetDevice);
    size_t availableSpace = 0;
    size_t consumed = 0;
    BOOLEAN scanXonXoff;
    UCHAR xonChar = 0;
    UCHAR xoffChar = 0;

    *BytesConsumed = 0;
    if (rxBuffer == NULL || Data == NULL || DataLength == 0) {
        return;
    }

    RingBufferGetAvailableSpace(rxBuffer, &availableSpace);
    scanXonXoff = ((TargetDevice->HandFlow.FlowReplace & SERIAL_AUTO_TRANSMIT) != 0);
    if (scanXonXoff) {
        xonChar = TargetDevice->SpecialChars.XonChar;
        xoffChar = TargetDevice->SpecialChars.XoffChar;
    }

    if (scanXonXoff) {
        UCHAR chunkBuf[256];
        size_t chunkLen = 0;
        size_t effectiveSpace = availableSpace;

        while (consumed < DataLength) {
            UCHAR ch = Data[consumed];

            if (xoffChar != 0 && ch == xoffChar) {
                if (chunkLen > 0) {
                    RingBufferWrite(rxBuffer, chunkBuf, chunkLen);
                    effectiveSpace -= chunkLen;
                    chunkLen = 0;
                }
                TargetDevice->TxHeldByXoff = TRUE;
                consumed++;
                continue;
            }
            if (xonChar != 0 && ch == xonChar) {
                if (chunkLen > 0) {
                    RingBufferWrite(rxBuffer, chunkBuf, chunkLen);
                    effectiveSpace -= chunkLen;
                    chunkLen = 0;
                }
                TargetDevice->TxHeldByXoff = FALSE;
                consumed++;
                continue;
            }

            if (effectiveSpace == 0) {
                if (AllowPartial) {
                    break;
                }
                // 广播模式下目标缓冲满时不阻塞其他目标，丢弃无法写入的剩余字节
                consumed = DataLength;
                break;
            }

            chunkBuf[chunkLen++] = ch;
            consumed++;

            if (chunkLen == sizeof(chunkBuf) || chunkLen == effectiveSpace) {
                RingBufferWrite(rxBuffer, chunkBuf, chunkLen);
                effectiveSpace -= chunkLen;
                chunkLen = 0;
            }
        }

        if (chunkLen > 0) {
            RingBufferWrite(rxBuffer, chunkBuf, chunkLen);
        }
    } else {
        size_t toWrite = (availableSpace < DataLength) ? availableSpace : DataLength;
        if (toWrite > 0) {
            RingBufferWrite(rxBuffer, Data, toWrite);
        }
        consumed = AllowPartial ? toWrite : DataLength;
    }

    *BytesConsumed = consumed;
}

static
VOID
QueuePushBytesToPeerLocked(
    _In_  PDEVICE_CONTEXT   SourceDevice,
    _In_  PUCHAR            Data,
    _In_  size_t            DataLength,
    _Out_ size_t           *BytesConsumed
    )
{
    PSERIAL_PAIR_CHANNEL channel = SourceDevice->PairChannel;
    PDEVICE_CONTEXT targets[MAX_CHANNEL_MEMBERS];
    ULONG targetCount;
    size_t consumed = 0;

    *BytesConsumed = 0;
    if (channel == NULL || Data == NULL || DataLength == 0) {
        return;
    }

    targetCount = PairChannel_GetTargetsLocked(SourceDevice, targets, MAX_CHANNEL_MEMBERS);

    // 0 个目标端（例如尚无副端上线）：按波特率配额或直接消费，避免写请求永久挂死
    if (targetCount == 0) {
        BOOLEAN hasBaudLimit = FALSE;
        size_t allowed = QueueComputeBaudAllowedBytesLocked(SourceDevice, &hasBaudLimit);
        size_t toConsume = DataLength;

        if (hasBaudLimit) {
            if (allowed == 0) {
                if (SourceDevice->BaudPaceTimer != NULL) {
                    WdfTimerStart(SourceDevice->BaudPaceTimer, WDF_REL_TIMEOUT_IN_MS(10));
                }
                *BytesConsumed = 0;
                return;
            }
            if (toConsume > allowed) {
                toConsume = allowed;
            }
        }

        InterlockedExchangeAdd64((volatile LONG64 *)&SourceDevice->TxBytesTotal, (LONG64)toConsume);
        QueueConsumeBaudBudgetLocked(SourceDevice, toConsume);
        if (hasBaudLimit && toConsume < DataLength && SourceDevice->TxBitBudget < 10ULL && SourceDevice->BaudPaceTimer != NULL) {
            WdfTimerStart(SourceDevice->BaudPaceTimer, WDF_REL_TIMEOUT_IN_MS(10));
        }
        *BytesConsumed = toConsume;
        return;
    }

    // 单目标模式（Pair / Loopback / Split副->主 / Join源->主）：完整保留 128KB 背压、XON/XOFF 与令牌桶限速
    if (targetCount == 1) {
        PDEVICE_CONTEXT peerDevice = targets[0];
        PRING_BUFFER peerRxBuffer = PairChannel_GetRxBuffer(peerDevice);

        if (peerRxBuffer == NULL) {
            *BytesConsumed = 0;
            return;
        }

        while (consumed < DataLength) {
            size_t availableSpace = 0;
            size_t remaining = DataLength - consumed;
            size_t chunkLimit = remaining;
            size_t chunkConsumed = 0;
            size_t spaceBeforeWake = 0;
            size_t spaceAfterWake = 0;
            BOOLEAN hasBaudLimit = FALSE;
            size_t allowed = 0;

            RingBufferGetAvailableSpace(peerRxBuffer, &availableSpace);
            if (chunkLimit > availableSpace) {
                chunkLimit = availableSpace;
            }

            allowed = QueueComputeBaudAllowedBytesLocked(SourceDevice, &hasBaudLimit);
            if (hasBaudLimit) {
                if (allowed == 0) {
                    if (SourceDevice->BaudPaceTimer != NULL) {
                        WdfTimerStart(SourceDevice->BaudPaceTimer, WDF_REL_TIMEOUT_IN_MS(10));
                    }
                    break;
                }
                if (chunkLimit > allowed) {
                    chunkLimit = allowed;
                }
            }

            // 注意：即使 chunkLimit == 0，若存在 XON/XOFF 扫描也允许消费控制字符
            if (chunkLimit == 0 && !(peerDevice->HandFlow.FlowReplace & SERIAL_AUTO_TRANSMIT)) {
                break;
            }

            QueueWriteBytesToSingleTargetLocked(
                peerDevice,
                Data + consumed,
                (chunkLimit > 0) ? chunkLimit : remaining,
                TRUE,
                &chunkConsumed);

            if (chunkConsumed == 0) {
                break;
            }

            consumed += chunkConsumed;
            InterlockedExchangeAdd64((volatile LONG64 *)&SourceDevice->TxBytesTotal, (LONG64)chunkConsumed);
            QueueConsumeBaudBudgetLocked(SourceDevice, chunkConsumed);

            RingBufferGetAvailableSpace(peerRxBuffer, &spaceBeforeWake);
            QueueWakePeerReadsLocked(peerDevice, peerRxBuffer);
            RingBufferGetAvailableSpace(peerRxBuffer, &spaceAfterWake);

            if (hasBaudLimit && consumed < DataLength && SourceDevice->TxBitBudget < 10ULL) {
                if (SourceDevice->BaudPaceTimer != NULL) {
                    WdfTimerStart(SourceDevice->BaudPaceTimer, WDF_REL_TIMEOUT_IN_MS(10));
                }
                break;
            }

            if (consumed < DataLength && spaceAfterWake == 0 && spaceAfterWake == spaceBeforeWake) {
                break;
            }
        }

        QueueUpdateRxAutoFlowControlLocked(peerDevice);
        *BytesConsumed = consumed;
        return;
    }

    // 多目标广播模式（Split主->多副 / Join主->多源 / Bundle全互联）
    // 跳过未打开的副端，避免单端未打开或慢读者阻塞整条广播链路
    while (consumed < DataLength) {
        size_t chunkLen = DataLength - consumed;
        BOOLEAN hasBaudLimit = FALSE;
        size_t allowed = QueueComputeBaudAllowedBytesLocked(SourceDevice, &hasBaudLimit);
        ULONG i;

        if (hasBaudLimit) {
            if (allowed == 0) {
                if (SourceDevice->BaudPaceTimer != NULL) {
                    WdfTimerStart(SourceDevice->BaudPaceTimer, WDF_REL_TIMEOUT_IN_MS(10));
                }
                break;
            }
            if (chunkLen > allowed) {
                chunkLen = allowed;
            }
        }

        for (i = 0; i < targetCount; i++) {
            PDEVICE_CONTEXT target = targets[i];
            PRING_BUFFER targetRxBuffer;
            size_t dummyConsumed = 0;

            if (ReadNoFence(&target->IsOpen) == 0) {
                continue;
            }

            targetRxBuffer = PairChannel_GetRxBuffer(target);
            if (targetRxBuffer == NULL) {
                continue;
            }

            QueueWriteBytesToSingleTargetLocked(
                target,
                Data + consumed,
                chunkLen,
                FALSE,
                &dummyConsumed);

            QueueWakePeerReadsLocked(target, targetRxBuffer);
            QueueUpdateRxAutoFlowControlLocked(target);
        }

        consumed += chunkLen;
        InterlockedExchangeAdd64((volatile LONG64 *)&SourceDevice->TxBytesTotal, (LONG64)chunkLen);
        QueueConsumeBaudBudgetLocked(SourceDevice, chunkLen);

        if (hasBaudLimit && consumed < DataLength && SourceDevice->TxBitBudget < 10ULL) {
            if (SourceDevice->BaudPaceTimer != NULL) {
                WdfTimerStart(SourceDevice->BaudPaceTimer, WDF_REL_TIMEOUT_IN_MS(10));
            }
            break;
        }
    }

    *BytesConsumed = consumed;
}

static
BOOLEAN
QueueDrainDeviceWritesLocked(
    _In_  PDEVICE_CONTEXT   SourceDevice
    )
{
    PSERIAL_PAIR_CHANNEL channel = SourceDevice->PairChannel;
    BOOLEAN didProgress = FALSE;

    if (channel == NULL || SourceDevice->WriteQueue == NULL) {
        return FALSE;
    }

    for (;;) {
        WDFREQUEST foundReq = NULL;
        WDFREQUEST retrievedReq = NULL;
        WDFMEMORY memory = NULL;
        PREQUEST_CONTEXT reqCtx = NULL;
        size_t reqLen = 0;
        size_t remaining = 0;
        size_t consumed = 0;
        PUCHAR buffer = NULL;
        NTSTATUS findStatus;

        // 受硬件、软件流控或 Break 信号阻塞时停止出队
        if (QueueGetTxHoldReasonsLocked(SourceDevice) &
            (SERIAL_TX_WAITING_FOR_CTS |
             SERIAL_TX_WAITING_FOR_DSR |
             SERIAL_TX_WAITING_FOR_DCD |
             SERIAL_TX_WAITING_FOR_XON |
             SERIAL_TX_WAITING_ON_BREAK)) {
            break;
        }

        // 严格按 FIFO 顺序窥视队首请求，未写完前不出队，保证多写请求不乱序
        findStatus = WdfIoQueueFindRequest(
            SourceDevice->WriteQueue,
            NULL,
            NULL,
            NULL,
            &foundReq);
        if (!NT_SUCCESS(findStatus) || foundReq == NULL) {
            break;
        }

        if (!NT_SUCCESS(WdfRequestRetrieveInputMemory(foundReq, &memory))) {
            if (NT_SUCCESS(WdfIoQueueRetrieveFoundRequest(SourceDevice->WriteQueue, foundReq, &retrievedReq))) {
                WdfRequestComplete(retrievedReq, STATUS_INVALID_PARAMETER);
            }
            WdfObjectDereference(foundReq);
            didProgress = TRUE;
            continue;
        }

        buffer = (PUCHAR)WdfMemoryGetBuffer(memory, &reqLen);
        reqCtx = GetRequestContext(foundReq);
        if (reqCtx->BytesWritten >= reqLen) {
            if (NT_SUCCESS(WdfIoQueueRetrieveFoundRequest(SourceDevice->WriteQueue, foundReq, &retrievedReq))) {
                WdfRequestCompleteWithInformation(retrievedReq, STATUS_SUCCESS, reqLen);
            }
            WdfObjectDereference(foundReq);
            didProgress = TRUE;
            continue;
        }

        remaining = reqLen - reqCtx->BytesWritten;
        QueuePushBytesToPeerLocked(
            SourceDevice,
            buffer + reqCtx->BytesWritten,
            remaining,
            &consumed);

        if (consumed > 0) {
            reqCtx->BytesWritten += consumed;
            didProgress = TRUE;
        }

        if (reqCtx->BytesWritten >= reqLen) {
            if (NT_SUCCESS(WdfIoQueueRetrieveFoundRequest(SourceDevice->WriteQueue, foundReq, &retrievedReq))) {
                WdfRequestCompleteWithInformation(retrievedReq, STATUS_SUCCESS, reqLen);
            }
            WdfObjectDereference(foundReq);
            continue;
        }

        // 当前请求尚未写完，保持其在队首等待下次可用空间或信号恢复
        WdfObjectDereference(foundReq);
        break;
    }

    // 若写队列已空，停止写超时定时器
    if (SourceDevice->WriteTimeoutTimer != NULL) {
        ULONG queueRequests = 0;
        WdfIoQueueGetState(SourceDevice->WriteQueue, &queueRequests, NULL);
        if (queueRequests == 0) {
            WdfTimerStop(SourceDevice->WriteTimeoutTimer, FALSE);
        }
    }

    return didProgress;
}

VOID
QueueResumePendingWritesLocked(
    _In_  PDEVICE_CONTEXT   SourceDevice
    )
{
    PSERIAL_PAIR_CHANNEL channel;

    if (SourceDevice == NULL || SourceDevice->PairChannel == NULL) {
        return;
    }

    channel = SourceDevice->PairChannel;

    // 防止互唤醒形成递归调用
    if (channel->ResumingWrites) {
        return;
    }

    channel->ResumingWrites = TRUE;
    for (;;) {
        BOOLEAN anyProgress = FALSE;
        ULONG i;

        for (i = 0; i < channel->MemberCount; i++) {
            PDEVICE_CONTEXT member = channel->Members[i];
            if (member != NULL && QueueDrainDeviceWritesLocked(member)) {
                anyProgress = TRUE;
            }
        }

        if (!anyProgress) {
            break;
        }
    }
    channel->ResumingWrites = FALSE;
}

NTSTATUS
QueueCreate(
    _In_  PDEVICE_CONTEXT   DeviceContext
    )
{
    NTSTATUS                status;
    WDFDEVICE               device = DeviceContext->Device;
    WDF_IO_QUEUE_CONFIG     queueConfig;
    WDF_OBJECT_ATTRIBUTES   queueAttributes;
    WDF_TIMER_CONFIG        timerConfig;
    WDF_OBJECT_ATTRIBUTES   timerAttributes;
    WDFQUEUE                queue;
    PQUEUE_CONTEXT          queueContext;

    //
    // 创建默认并行分发队列
    //
    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(
                            &queueConfig,
                            WdfIoQueueDispatchParallel);

    queueConfig.EvtIoRead           = EvtIoRead;
    queueConfig.EvtIoWrite          = EvtIoWrite;
    queueConfig.EvtIoDeviceControl  = EvtIoDeviceControl;

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(
                            &queueAttributes,
                            QUEUE_CONTEXT);

    status = WdfIoQueueCreate(
                            device,
                            &queueConfig,
                            &queueAttributes,
                            &queue);

    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfIoQueueCreate default queue failed 0x%x", status);
        return status;
    }

    queueContext = GetQueueContext(queue);
    queueContext->Queue = queue;
    queueContext->DeviceContext = DeviceContext;

    //
    // 创建挂起未决读取请求的手动队列
    //
    WDF_IO_QUEUE_CONFIG_INIT(
                            &queueConfig,
                            WdfIoQueueDispatchManual);
    queueConfig.EvtIoCanceledOnQueue = EvtIoCanceledOnQueue;

    status = WdfIoQueueCreate(
                            device,
                            &queueConfig,
                            WDF_NO_OBJECT_ATTRIBUTES,
                            &queue);

    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfIoQueueCreate manual read queue failed 0x%x", status);
        return status;
    }

    queueContext->ReadQueue = queue;
    DeviceContext->ReadQueue = queue;

    //
    // 创建挂起未决写入请求（流控阻塞/背压）的手动队列
    //
    WDF_IO_QUEUE_CONFIG_INIT(
                            &queueConfig,
                            WdfIoQueueDispatchManual);
    queueConfig.EvtIoCanceledOnQueue = EvtIoCanceledOnQueue;

    status = WdfIoQueueCreate(
                            device,
                            &queueConfig,
                            WDF_NO_OBJECT_ATTRIBUTES,
                            &queue);

    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfIoQueueCreate manual write queue failed 0x%x", status);
        return status;
    }

    queueContext->WriteQueue = queue;
    DeviceContext->WriteQueue = queue;

    //
    // 创建挂起 IOCTL_SERIAL_WAIT_ON_MASK 请求的手动队列
    //
    WDF_IO_QUEUE_CONFIG_INIT(
                            &queueConfig,
                            WdfIoQueueDispatchManual);
    queueConfig.EvtIoCanceledOnQueue = EvtIoCanceledOnQueue;

    status = WdfIoQueueCreate(
                            device,
                            &queueConfig,
                            WDF_NO_OBJECT_ATTRIBUTES,
                            &queue);

    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfIoQueueCreate manual wait-mask queue failed 0x%x", status);
        return status;
    }

    queueContext->WaitMaskQueue = queue;
    DeviceContext->WaitMaskQueue = queue;

    //
    // 创建读请求超时定时器
    //
    WDF_TIMER_CONFIG_INIT(&timerConfig, EvtReadTimeoutTimer);
    WDF_OBJECT_ATTRIBUTES_INIT(&timerAttributes);
    timerAttributes.ParentObject = device;

    status = WdfTimerCreate(
                            &timerConfig,
                            &timerAttributes,
                            &DeviceContext->ReadTimeoutTimer);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfTimerCreate read timeout timer failed 0x%x", status);
        return status;
    }

    //
    // 创建写请求超时定时器
    //
    WDF_TIMER_CONFIG_INIT(&timerConfig, EvtWriteTimeoutTimer);
    WDF_OBJECT_ATTRIBUTES_INIT(&timerAttributes);
    timerAttributes.ParentObject = device;

    status = WdfTimerCreate(
                            &timerConfig,
                            &timerAttributes,
                            &DeviceContext->WriteTimeoutTimer);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfTimerCreate write timeout timer failed 0x%x", status);
        return status;
    }

    //
    // 创建波特率仿真令牌桶周期定时器（10ms，按需启停）
    //
    WDF_TIMER_CONFIG_INIT_PERIODIC(&timerConfig, EvtBaudPaceTimer, 10);
    WDF_OBJECT_ATTRIBUTES_INIT(&timerAttributes);
    timerAttributes.ParentObject = device;

    status = WdfTimerCreate(
                            &timerConfig,
                            &timerAttributes,
                            &DeviceContext->BaudPaceTimer);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfTimerCreate baud pace timer failed 0x%x", status);
        return status;
    }

    return status;
}

NTSTATUS
RequestCopyFromBuffer(
    _In_  WDFREQUEST        Request,
    _In_  PVOID             SourceBuffer,
    _In_  size_t            NumBytesToCopyFrom
    )
{
    NTSTATUS                status;
    WDFMEMORY               memory;

    status = WdfRequestRetrieveOutputMemory(Request, &memory);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfRequestRetrieveOutputMemory failed 0x%x", status);
        return status;
    }

    status = WdfMemoryCopyFromBuffer(memory, 0,
                            SourceBuffer, NumBytesToCopyFrom);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfMemoryCopyFromBuffer failed 0x%x", status);
        return status;
    }

    WdfRequestSetInformation(Request, NumBytesToCopyFrom);
    return status;
}

NTSTATUS
RequestCopyToBuffer(
    _In_  WDFREQUEST        Request,
    _In_  PVOID             DestinationBuffer,
    _In_  size_t            NumBytesToCopyTo
    )
{
    NTSTATUS                status;
    WDFMEMORY               memory;

    status = WdfRequestRetrieveInputMemory(Request, &memory);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfRequestRetrieveInputMemory failed 0x%x", status);
        return status;
    }

    status = WdfMemoryCopyToBuffer(memory, 0,
                            DestinationBuffer, NumBytesToCopyTo);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfMemoryCopyToBuffer failed 0x%x", status);
        return status;
    }

    return status;
}

VOID
EvtIoWrite(
    _In_  WDFQUEUE          Queue,
    _In_  WDFREQUEST        Request,
    _In_  size_t            Length
    )
{
    NTSTATUS                status;
    PQUEUE_CONTEXT          queueContext = GetQueueContext(Queue);
    PDEVICE_CONTEXT         deviceContext = queueContext->DeviceContext;
    PSERIAL_PAIR_CHANNEL    channel = deviceContext->PairChannel;
    WDFMEMORY               memory;
    PUCHAR                  writeBuffer;
    PREQUEST_CONTEXT        reqCtx;
    ULONG                   queueRequests = 0;
    ULONG                   holdReasons = 0;
    size_t                  consumed = 0;
    SERIAL_TIMEOUTS         timeouts = {0};
    ULONGLONG               totalTimeoutMs = 0;

    if (Length == 0) {
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, 0);
        return;
    }

    // 监控子路径仅允许只读查询，禁止执行写入
    if (IsMonitorRequest(Request)) {
        WdfRequestComplete(Request, STATUS_ACCESS_DENIED);
        return;
    }

    status = WdfRequestRetrieveInputMemory(Request, &memory);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfRequestRetrieveInputMemory failed 0x%x", status);
        WdfRequestComplete(Request, status);
        return;
    }

    writeBuffer = (PUCHAR)WdfMemoryGetBuffer(memory, NULL);
    reqCtx = GetRequestContext(Request);
    reqCtx->BytesWritten = 0;

    // 若尚未配对，直接丢弃数据并成功返回，模拟开路状态
    if (channel == NULL) {
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, Length);
        return;
    }

    // 计算写请求总超时时间
    GetTimeouts(deviceContext, &timeouts);
    totalTimeoutMs = (ULONGLONG)timeouts.WriteTotalTimeoutMultiplier * Length +
                     timeouts.WriteTotalTimeoutConstant;
    if (totalTimeoutMs > 0x7FFFFFFFULL) {
        totalTimeoutMs = 0x7FFFFFFFULL;
    }

    PairChannel_Lock(channel);

    // 仅当写队列为空且未被流控暂停时，尝试直接写入
    WdfIoQueueGetState(queueContext->WriteQueue, &queueRequests, NULL);
    holdReasons = QueueGetTxHoldReasonsLocked(deviceContext) &
                  (SERIAL_TX_WAITING_FOR_CTS |
                   SERIAL_TX_WAITING_FOR_DSR |
                   SERIAL_TX_WAITING_FOR_DCD |
                   SERIAL_TX_WAITING_FOR_XON |
                   SERIAL_TX_WAITING_ON_BREAK);

    if (queueRequests == 0 && holdReasons == 0) {
        QueuePushBytesToPeerLocked(deviceContext, writeBuffer, Length, &consumed);
        reqCtx->BytesWritten = consumed;

        // 若刚刚推送的数据里包含对端 XON，统一唤醒通道内挂起的写请求
        QueueResumePendingWritesLocked(deviceContext);
    }

    if (reqCtx->BytesWritten >= Length) {
        PairChannel_Unlock(channel);
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, Length);
        return;
    }

    // 受流控阻塞或环形缓冲已满，在持锁状态下转发至写队列挂起（避免唤醒丢失竞态）
    status = WdfRequestForwardToIoQueue(Request, queueContext->WriteQueue);
    PairChannel_Unlock(channel);

    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfRequestForwardToIoQueue(WriteQueue) failed 0x%x", status);
        WdfRequestCompleteWithInformation(Request, status, reqCtx->BytesWritten);
        return;
    }

    if (totalTimeoutMs > 0 && deviceContext->WriteTimeoutTimer != NULL) {
        WdfTimerStart(deviceContext->WriteTimeoutTimer, WDF_REL_TIMEOUT_IN_MS(totalTimeoutMs));
    }
}

VOID
EvtIoRead(
    _In_  WDFQUEUE          Queue,
    _In_  WDFREQUEST        Request,
    _In_  size_t            Length
    )
{
    NTSTATUS                status;
    PQUEUE_CONTEXT          queueContext = GetQueueContext(Queue);
    PDEVICE_CONTEXT         deviceContext = queueContext->DeviceContext;
    PSERIAL_PAIR_CHANNEL    channel = deviceContext->PairChannel;
    WDFMEMORY               memory;
    PVOID                   readBuffer;
    PRING_BUFFER            rxBuffer;
    size_t                  availableData = 0;
    size_t                  bytesCopied = 0;
    SERIAL_TIMEOUTS         timeouts = {0};
    BOOLEAN                 immediateReturn = FALSE;
    ULONGLONG               totalTimeoutMs = 0;

    if (Length == 0) {
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, 0);
        return;
    }

    // 监控子路径仅允许只读查询，禁止执行读取
    if (IsMonitorRequest(Request)) {
        WdfRequestComplete(Request, STATUS_ACCESS_DENIED);
        return;
    }

    status = WdfRequestRetrieveOutputMemory(Request, &memory);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfRequestRetrieveOutputMemory failed 0x%x", status);
        WdfRequestComplete(Request, status);
        return;
    }

    readBuffer = WdfMemoryGetBuffer(memory, NULL);

    // 读取当前超时配置并计算总超时毫秒数
    GetTimeouts(deviceContext, &timeouts);
    immediateReturn = (timeouts.ReadIntervalTimeout == MAXULONG &&
                       timeouts.ReadTotalTimeoutMultiplier == 0 &&
                       timeouts.ReadTotalTimeoutConstant == 0);

    if (timeouts.ReadIntervalTimeout == MAXULONG &&
        timeouts.ReadTotalTimeoutMultiplier == MAXULONG) {
        totalTimeoutMs = timeouts.ReadTotalTimeoutConstant;
    } else {
        totalTimeoutMs = (ULONGLONG)timeouts.ReadTotalTimeoutMultiplier * Length +
                         timeouts.ReadTotalTimeoutConstant;
    }

    if (totalTimeoutMs > 0x7FFFFFFFULL) {
        totalTimeoutMs = 0x7FFFFFFFULL;
    }

    // 若未绑定通道，按超时策略立即返回或挂入手动队列等待
    if (channel == NULL) {
        if (immediateReturn) {
            WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, 0);
            return;
        }

        status = WdfRequestForwardToIoQueue(Request, queueContext->ReadQueue);
        if (!NT_SUCCESS(status)) {
            Trace(TRACE_LEVEL_ERROR,
                "Error: WdfRequestForwardToIoQueue failed 0x%x", status);
            WdfRequestComplete(Request, status);
            return;
        }

        if (totalTimeoutMs > 0 && deviceContext->ReadTimeoutTimer != NULL) {
            WdfTimerStart(deviceContext->ReadTimeoutTimer, WDF_REL_TIMEOUT_IN_MS(totalTimeoutMs));
        }
        return;
    }

    PairChannel_Lock(channel);

    rxBuffer = PairChannel_GetRxBuffer(deviceContext);
    if (rxBuffer != NULL) {
        RingBufferGetAvailableData(rxBuffer, &availableData);
    }

    if (availableData > 0 && rxBuffer != NULL) {
        // 缓冲区有数据，立即读取并在释放锁前更新接收水位与唤醒上游背压写请求
        status = RingBufferRead(rxBuffer, (BYTE*)readBuffer, Length, &bytesCopied);
        InterlockedExchangeAdd64((volatile LONG64 *)&deviceContext->RxBytesTotal, (LONG64)bytesCopied);
        QueueUpdateRxAutoFlowControlLocked(deviceContext);
        QueueResumePendingWritesLocked(deviceContext);

        PairChannel_Unlock(channel);

        WdfRequestCompleteWithInformation(Request, status, bytesCopied);
        return;
    }

    // 无数据时遵循 Win32 串口“立即返回”语义
    if (immediateReturn) {
        PairChannel_Unlock(channel);
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, 0);
        return;
    }

    // 在持锁状态下将读请求转发到 Manual ReadQueue，消除与 EvtIoWrite 的唤醒丢失竞态
    status = WdfRequestForwardToIoQueue(Request, queueContext->ReadQueue);
    PairChannel_Unlock(channel);

    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfRequestForwardToIoQueue failed 0x%x", status);
        WdfRequestComplete(Request, status);
        return;
    }

    // 若配置了总超时时间，则启动读超时定时器
    if (totalTimeoutMs > 0 && deviceContext->ReadTimeoutTimer != NULL) {
        WdfTimerStart(deviceContext->ReadTimeoutTimer, WDF_REL_TIMEOUT_IN_MS(totalTimeoutMs));
    }
}

VOID
EvtIoDeviceControl(
    _In_  WDFQUEUE          Queue,
    _In_  WDFREQUEST        Request,
    _In_  size_t            OutputBufferLength,
    _In_  size_t            InputBufferLength,
    _In_  ULONG             IoControlCode
    )
{
    NTSTATUS                status = STATUS_SUCCESS;
    PQUEUE_CONTEXT          queueContext = GetQueueContext(Queue);
    PDEVICE_CONTEXT         deviceContext = queueContext->DeviceContext;
    UNREFERENCED_PARAMETER  (OutputBufferLength);
    UNREFERENCED_PARAMETER  (InputBufferLength);

    // 监控子路径句柄仅放行只读指标查询与限速开关控制
    if (IsMonitorRequest(Request)) {
        switch (IoControlCode) {
        case IOCTL_VSERIAL_GET_PORT_METRICS:
        case IOCTL_VSERIAL_SET_EMULATE_BAUD:
        case IOCTL_SERIAL_GET_STATS:
        case IOCTL_SERIAL_CLEAR_STATS:
        case IOCTL_SERIAL_GET_COMMSTATUS:
        case IOCTL_SERIAL_GET_MODEMSTATUS:
        case IOCTL_SERIAL_GET_BAUD_RATE:
        case IOCTL_SERIAL_GET_LINE_CONTROL:
        case IOCTL_SERIAL_GET_DTRRTS:
            break;
        default:
            WdfRequestComplete(Request, STATUS_ACCESS_DENIED);
            return;
        }
    }

    switch (IoControlCode)
    {
    case IOCTL_SERIAL_SET_BAUD_RATE:
    {
        SERIAL_BAUD_RATE baudRateBuffer = {0};
        status = RequestCopyToBuffer(Request, &baudRateBuffer, sizeof(baudRateBuffer));
        if (NT_SUCCESS(status)) {
            SetBaudRate(deviceContext, baudRateBuffer.BaudRate);
        }
        break;
    }

    case IOCTL_SERIAL_GET_BAUD_RATE:
    {
        SERIAL_BAUD_RATE baudRateBuffer = {0};
        baudRateBuffer.BaudRate = GetBaudRate(deviceContext);
        status = RequestCopyFromBuffer(Request, &baudRateBuffer, sizeof(baudRateBuffer));
        break;
    }

    case IOCTL_SERIAL_SET_MODEM_CONTROL:
    {
        ULONG *modemControlRegister = GetModemControlRegisterPtr(deviceContext);
        ASSERT(modemControlRegister);

        status = RequestCopyToBuffer(Request, modemControlRegister, sizeof(ULONG));
        if (NT_SUCCESS(status)) {
            PairChannel_UpdateModemLines(deviceContext, *modemControlRegister);
        }
        break;
    }

    case IOCTL_SERIAL_GET_MODEM_CONTROL:
    {
        ULONG *modemControlRegister = GetModemControlRegisterPtr(deviceContext);
        ASSERT(modemControlRegister);

        status = RequestCopyFromBuffer(Request, modemControlRegister, sizeof(ULONG));
        break;
    }

    case IOCTL_SERIAL_SET_RTS:
    {
        deviceContext->ModemControlRegister |= SERIAL_MCR_RTS;
        PairChannel_UpdateModemLines(deviceContext, deviceContext->ModemControlRegister);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_SERIAL_CLR_RTS:
    {
        deviceContext->ModemControlRegister &= ~SERIAL_MCR_RTS;
        PairChannel_UpdateModemLines(deviceContext, deviceContext->ModemControlRegister);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_SERIAL_SET_DTR:
    {
        deviceContext->ModemControlRegister |= SERIAL_MCR_DTR;
        PairChannel_UpdateModemLines(deviceContext, deviceContext->ModemControlRegister);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_SERIAL_CLR_DTR:
    {
        deviceContext->ModemControlRegister &= ~SERIAL_MCR_DTR;
        PairChannel_UpdateModemLines(deviceContext, deviceContext->ModemControlRegister);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_SERIAL_GET_MODEMSTATUS:
    {
        ULONG modemStatus = deviceContext->ModemStatus;
        status = RequestCopyFromBuffer(Request, &modemStatus, sizeof(modemStatus));
        break;
    }

    case IOCTL_SERIAL_GET_COMMSTATUS:
    {
        SERIAL_STATUS serialStatus = {0};
        size_t availableData = 0;
        ULONG holdReasons = 0;
        ULONG pendingWrites = 0;
        ULONG errors = 0;

        if (deviceContext->PairChannel != NULL) {
            PairChannel_Lock(deviceContext->PairChannel);
            PRING_BUFFER rxBuf = PairChannel_GetRxBuffer(deviceContext);
            if (rxBuf != NULL) {
                RingBufferGetAvailableData(rxBuf, &availableData);
            }
            holdReasons = QueueGetTxHoldReasonsLocked(deviceContext);
            if (deviceContext->WriteQueue != NULL) {
                WdfIoQueueGetState(deviceContext->WriteQueue, &pendingWrites, NULL);
            }
            errors = deviceContext->CommErrors;
            deviceContext->CommErrors = 0;
            PairChannel_Unlock(deviceContext->PairChannel);
        } else {
            errors = deviceContext->CommErrors;
            deviceContext->CommErrors = 0;
        }

        serialStatus.AmountInInQueue = (ULONG)availableData;
        serialStatus.AmountInOutQueue = pendingWrites;
        serialStatus.Errors = errors;
        serialStatus.HoldReasons = holdReasons;

        status = RequestCopyFromBuffer(Request, &serialStatus, sizeof(serialStatus));
        break;
    }

    case IOCTL_SERIAL_SET_FIFO_CONTROL:
    {
        ULONG *fifoControlRegister = GetFifoControlRegisterPtr(deviceContext);
        ASSERT(fifoControlRegister);

        status = RequestCopyToBuffer(Request, fifoControlRegister, sizeof(ULONG));
        break;
    }

    case IOCTL_SERIAL_GET_LINE_CONTROL:
    {
        status = QueueProcessGetLineControl(queueContext, Request);
        break;
    }

    case IOCTL_SERIAL_SET_LINE_CONTROL:
    {
        status = QueueProcessSetLineControl(queueContext, Request);
        break;
    }

    case IOCTL_SERIAL_GET_TIMEOUTS:
    {
        SERIAL_TIMEOUTS timeoutValues = {0};
        GetTimeouts(deviceContext, &timeoutValues);
        status = RequestCopyFromBuffer(Request, (void*)&timeoutValues, sizeof(timeoutValues));
        break;
    }

    case IOCTL_SERIAL_SET_TIMEOUTS:
    {
        SERIAL_TIMEOUTS timeoutValues = {0};
        status = RequestCopyToBuffer(Request, (void*)&timeoutValues, sizeof(timeoutValues));

        if (NT_SUCCESS(status)) {
            if ((timeoutValues.ReadIntervalTimeout        == MAXULONG) &&
                (timeoutValues.ReadTotalTimeoutMultiplier == MAXULONG) &&
                (timeoutValues.ReadTotalTimeoutConstant   == MAXULONG)) {
                status = STATUS_INVALID_PARAMETER;
            }
        }

        if (NT_SUCCESS(status)) {
            SetTimeouts(deviceContext, timeoutValues);
        }
        break;
    }

    case IOCTL_SERIAL_SET_WAIT_MASK:
    {
        ULONG newMask = 0;
        status = RequestCopyToBuffer(Request, &newMask, sizeof(ULONG));
        if (NT_SUCCESS(status)) {
            deviceContext->WaitMask = newMask;
            deviceContext->HistoryEvents = 0;

            // 若之前已有等待请求在队列中，按规范以返回 0 结束它
            WDFREQUEST savedRequest;
            if (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(queueContext->WaitMaskQueue, &savedRequest))) {
                ULONG zeroEvent = 0;
                RequestCopyFromBuffer(savedRequest, &zeroEvent, sizeof(ULONG));
                WdfRequestComplete(savedRequest, STATUS_SUCCESS);
            }
        }
        break;
    }

    case IOCTL_SERIAL_GET_WAIT_MASK:
    {
        ULONG currentMask = deviceContext->WaitMask;
        status = RequestCopyFromBuffer(Request, &currentMask, sizeof(currentMask));
        break;
    }

    case IOCTL_SERIAL_WAIT_ON_MASK:
    {
        // 检查是否有匹配的历史事件已发生
        ULONG triggered = deviceContext->HistoryEvents & deviceContext->WaitMask;
        if (triggered != 0) {
            deviceContext->HistoryEvents &= ~triggered;
            status = RequestCopyFromBuffer(Request, &triggered, sizeof(ULONG));
            WdfRequestComplete(Request, status);
            return;
        }

        // 先清理旧请求（保证最多一个 Wait 请求排队）
        WDFREQUEST savedRequest;
        if (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(queueContext->WaitMaskQueue, &savedRequest))) {
            WdfRequestComplete(savedRequest, STATUS_UNSUCCESSFUL);
        }

        // 挂入手动队列，等待事件发生时唤醒
        status = WdfRequestForwardToIoQueue(Request, queueContext->WaitMaskQueue);
        if (!NT_SUCCESS(status)) {
            Trace(TRACE_LEVEL_ERROR,
                "Error: WdfRequestForwardToIoQueue failed 0x%x", status);
            WdfRequestComplete(Request, status);
        }
        return;
    }

    case IOCTL_SERIAL_PURGE:
    {
        ULONG purgeMask = 0;
        status = RequestCopyToBuffer(Request, &purgeMask, sizeof(ULONG));
        if (NT_SUCCESS(status)) {
            if (deviceContext->PairChannel != NULL) {
                PairChannel_Lock(deviceContext->PairChannel);
                if (purgeMask & SERIAL_PURGE_RXCLEAR) {
                    PRING_BUFFER rxBuf = PairChannel_GetRxBuffer(deviceContext);
                    if (rxBuf != NULL) {
                        RingBufferInitialize(rxBuf, rxBuf->Base, rxBuf->Size);
                    }
                    QueueUpdateRxAutoFlowControlLocked(deviceContext);
                    QueueResumePendingWritesLocked(deviceContext);
                }
                if (purgeMask & SERIAL_PURGE_TXCLEAR) {
                    PDEVICE_CONTEXT targets[MAX_CHANNEL_MEMBERS];
                    ULONG targetCount = PairChannel_GetTargetsLocked(deviceContext, targets, MAX_CHANNEL_MEMBERS);
                    if (targetCount == 1) {
                        PRING_BUFFER targetRxBuf = PairChannel_GetRxBuffer(targets[0]);
                        if (targetRxBuf != NULL) {
                            RingBufferInitialize(targetRxBuf, targetRxBuf->Base, targetRxBuf->Size);
                        }
                    }
                }
                PairChannel_Unlock(deviceContext->PairChannel);
            }

            // 取消挂起的读请求并停止超时定时器
            if (purgeMask & SERIAL_PURGE_RXABORT) {
                WDFREQUEST abortReq;
                if (deviceContext->ReadTimeoutTimer != NULL) {
                    WdfTimerStop(deviceContext->ReadTimeoutTimer, FALSE);
                }
                while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(queueContext->ReadQueue, &abortReq))) {
                    WdfRequestComplete(abortReq, STATUS_CANCELLED);
                }
            }

            // 取消挂起的写请求并停止写超时定时器
            if (purgeMask & SERIAL_PURGE_TXABORT) {
                WDFREQUEST abortReq;
                if (deviceContext->WriteTimeoutTimer != NULL) {
                    WdfTimerStop(deviceContext->WriteTimeoutTimer, FALSE);
                }
                while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(queueContext->WriteQueue, &abortReq))) {
                    PREQUEST_CONTEXT abortCtx = GetRequestContext(abortReq);
                    WdfRequestCompleteWithInformation(
                        abortReq,
                        STATUS_CANCELLED,
                        abortCtx != NULL ? abortCtx->BytesWritten : 0);
                }
            }
        }
        break;
    }

    case IOCTL_SERIAL_GET_PROPERTIES:
    {
        SERIAL_COMMPROP commProp = {0};

        commProp.PacketLength = sizeof(SERIAL_COMMPROP);
        commProp.PacketVersion = 2;
        commProp.ServiceMask = SERIAL_SP_SERIALCOMM;
        commProp.MaxTxQueue = PAIR_BUFFER_SIZE;
        commProp.MaxRxQueue = PAIR_BUFFER_SIZE;
        commProp.MaxBaud = SERIAL_BAUD_USER;
        commProp.ProvSubType = SERIAL_SP_RS232;

        commProp.ProvCapabilities =
            SERIAL_PCF_DTRDSR        |
            SERIAL_PCF_RTSCTS        |
            SERIAL_PCF_CD            |
            SERIAL_PCF_PARITY_CHECK  |
            SERIAL_PCF_XONXOFF       |
            SERIAL_PCF_SETXCHAR      |
            SERIAL_PCF_TOTALTIMEOUTS |
            SERIAL_PCF_INTTIMEOUTS;

        commProp.SettableParams =
            SERIAL_SP_PARITY         |
            SERIAL_SP_BAUD           |
            SERIAL_SP_DATABITS       |
            SERIAL_SP_STOPBITS       |
            SERIAL_SP_HANDSHAKING    |
            SERIAL_SP_PARITY_CHECK   |
            SERIAL_SP_CARRIER_DETECT;

        commProp.SettableBaud =
            SERIAL_BAUD_075          |
            SERIAL_BAUD_110          |
            SERIAL_BAUD_134_5        |
            SERIAL_BAUD_150          |
            SERIAL_BAUD_300          |
            SERIAL_BAUD_600          |
            SERIAL_BAUD_1200         |
            SERIAL_BAUD_1800         |
            SERIAL_BAUD_2400         |
            SERIAL_BAUD_4800         |
            SERIAL_BAUD_7200         |
            SERIAL_BAUD_9600         |
            SERIAL_BAUD_14400        |
            SERIAL_BAUD_19200        |
            SERIAL_BAUD_38400        |
            SERIAL_BAUD_56K          |
            SERIAL_BAUD_128K         |
            SERIAL_BAUD_115200       |
            SERIAL_BAUD_57600        |
            SERIAL_BAUD_USER;

        commProp.SettableData =
            SERIAL_DATABITS_5        |
            SERIAL_DATABITS_6        |
            SERIAL_DATABITS_7        |
            SERIAL_DATABITS_8;

        commProp.SettableStopParity =
            SERIAL_STOPBITS_10       |
            SERIAL_STOPBITS_15       |
            SERIAL_STOPBITS_20       |
            SERIAL_PARITY_NONE       |
            SERIAL_PARITY_ODD        |
            SERIAL_PARITY_EVEN       |
            SERIAL_PARITY_MARK       |
            SERIAL_PARITY_SPACE;

        commProp.CurrentTxQueue = 0;
        commProp.CurrentRxQueue = PAIR_BUFFER_SIZE;

        status = RequestCopyFromBuffer(Request, &commProp, sizeof(SERIAL_COMMPROP));
        break;
    }

    case IOCTL_SERIAL_GET_HANDFLOW:
    {
        status = RequestCopyFromBuffer(Request, &deviceContext->HandFlow, sizeof(SERIAL_HANDFLOW));
        break;
    }

    case IOCTL_SERIAL_SET_HANDFLOW:
    {
        SERIAL_HANDFLOW newHandflow = {0};
        status = RequestCopyToBuffer(Request, &newHandflow, sizeof(SERIAL_HANDFLOW));
        if (NT_SUCCESS(status)) {
            ULONG rtsMode = newHandflow.FlowReplace & SERIAL_RTS_MASK;
            ULONG dtrMode = newHandflow.ControlHandShake & SERIAL_DTR_MASK;

            if (deviceContext->PairChannel != NULL) {
                PairChannel_Lock(deviceContext->PairChannel);
                deviceContext->HandFlow = newHandflow;

                // 按 Win32 规范同步 RTS / DTR 初始控制线电平
                if (rtsMode == SERIAL_RTS_CONTROL || rtsMode == SERIAL_RTS_HANDSHAKE) {
                    deviceContext->ModemControlRegister |= SERIAL_MCR_RTS;
                } else if (rtsMode == 0) {
                    deviceContext->ModemControlRegister &= ~SERIAL_MCR_RTS;
                }

                if (dtrMode == SERIAL_DTR_CONTROL || dtrMode == SERIAL_DTR_HANDSHAKE) {
                    deviceContext->ModemControlRegister |= SERIAL_MCR_DTR;
                } else if (dtrMode == 0) {
                    deviceContext->ModemControlRegister &= ~SERIAL_MCR_DTR;
                }

                QueueUpdateRxAutoFlowControlLocked(deviceContext);
                PairChannel_UpdateModemLinesLocked(deviceContext);
                QueueResumePendingWritesLocked(deviceContext);

                PairChannel_Unlock(deviceContext->PairChannel);
            } else {
                deviceContext->HandFlow = newHandflow;
                if (rtsMode == SERIAL_RTS_CONTROL || rtsMode == SERIAL_RTS_HANDSHAKE) {
                    deviceContext->ModemControlRegister |= SERIAL_MCR_RTS;
                } else if (rtsMode == 0) {
                    deviceContext->ModemControlRegister &= ~SERIAL_MCR_RTS;
                }
                if (dtrMode == SERIAL_DTR_CONTROL || dtrMode == SERIAL_DTR_HANDSHAKE) {
                    deviceContext->ModemControlRegister |= SERIAL_MCR_DTR;
                } else if (dtrMode == 0) {
                    deviceContext->ModemControlRegister &= ~SERIAL_MCR_DTR;
                }
            }
        }
        break;
    }

    case IOCTL_SERIAL_GET_CHARS:
    {
        status = RequestCopyFromBuffer(Request, &deviceContext->SpecialChars, sizeof(SERIAL_CHARS));
        break;
    }

    case IOCTL_SERIAL_SET_CHARS:
    {
        SERIAL_CHARS newChars = {0};
        status = RequestCopyToBuffer(Request, &newChars, sizeof(SERIAL_CHARS));
        if (NT_SUCCESS(status)) {
            deviceContext->SpecialChars = newChars;
        }
        break;
    }

    case IOCTL_SERIAL_CONFIG_SIZE:
    {
        ULONG configSize = 0;
        status = RequestCopyFromBuffer(Request, &configSize, sizeof(ULONG));
        break;
    }

    case IOCTL_SERIAL_GET_DTRRTS:
    {
        ULONG dtrRts = 0;
        ULONG rtsMode = deviceContext->HandFlow.FlowReplace & SERIAL_RTS_MASK;
        ULONG dtrMode = deviceContext->HandFlow.ControlHandShake & SERIAL_DTR_MASK;
        BOOLEAN dtrOn = (dtrMode == SERIAL_DTR_HANDSHAKE)
            ? !deviceContext->AutoDtrDeasserted
            : ((deviceContext->ModemControlRegister & SERIAL_MCR_DTR) != 0 && !deviceContext->AutoDtrDeasserted);
        BOOLEAN rtsOn = (rtsMode == SERIAL_RTS_HANDSHAKE)
            ? !deviceContext->AutoRtsDeasserted
            : ((deviceContext->ModemControlRegister & SERIAL_MCR_RTS) != 0 && !deviceContext->AutoRtsDeasserted);

        if (dtrOn) {
            dtrRts |= SERIAL_DTR_STATE;
        }
        if (rtsOn) {
            dtrRts |= SERIAL_RTS_STATE;
        }
        status = RequestCopyFromBuffer(Request, &dtrRts, sizeof(ULONG));
        break;
    }

    case IOCTL_SERIAL_GET_STATS:
    {
        SERIALPERF_STATS perfStats = {0};
        perfStats.ReceivedCount = (ULONG)InterlockedCompareExchange64((volatile LONG64 *)&deviceContext->RxBytesTotal, 0, 0);
        perfStats.TransmittedCount = (ULONG)InterlockedCompareExchange64((volatile LONG64 *)&deviceContext->TxBytesTotal, 0, 0);
        status = RequestCopyFromBuffer(Request, &perfStats, sizeof(perfStats));
        break;
    }

    case IOCTL_SERIAL_CLEAR_STATS:
    {
        InterlockedExchange64((volatile LONG64 *)&deviceContext->RxBytesTotal, 0);
        InterlockedExchange64((volatile LONG64 *)&deviceContext->TxBytesTotal, 0);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_VSERIAL_GET_PORT_METRICS:
    {
        VSERIAL_PORT_METRICS metrics = {0};
        if (deviceContext->PairChannel != NULL) {
            PairChannel_Lock(deviceContext->PairChannel);
            FillPortMetricsLocked(deviceContext, &metrics);
            PairChannel_Unlock(deviceContext->PairChannel);
        } else {
            FillPortMetricsLocked(deviceContext, &metrics);
        }
        status = RequestCopyFromBuffer(Request, &metrics, sizeof(metrics));
        break;
    }

    case IOCTL_VSERIAL_SET_EMULATE_BAUD:
    {
        ULONG enableFlag = 0;
        status = RequestCopyToBuffer(Request, &enableFlag, sizeof(enableFlag));
        if (NT_SUCCESS(status)) {
            if (deviceContext->PairChannel != NULL) {
                PairChannel_Lock(deviceContext->PairChannel);
                deviceContext->EmulateBaudRate = (enableFlag != 0);
                deviceContext->LastPaceTickMs = GetTickCount64();
                deviceContext->TxBitBudget = 0;
                if (!deviceContext->EmulateBaudRate) {
                    if (deviceContext->BaudPaceTimer != NULL) {
                        WdfTimerStop(deviceContext->BaudPaceTimer, FALSE);
                    }
                    QueueResumePendingWritesLocked(deviceContext);
                }
                PairChannel_Unlock(deviceContext->PairChannel);
            } else {
                deviceContext->EmulateBaudRate = (enableFlag != 0);
                deviceContext->LastPaceTickMs = GetTickCount64();
                deviceContext->TxBitBudget = 0;
            }
        }
        break;
    }

    case IOCTL_SERIAL_LSRMST_INSERT:
    case IOCTL_SERIAL_XOFF_COUNTER:
        status = STATUS_SUCCESS;
        break;

    case IOCTL_SERIAL_SET_BREAK_ON:
    {
        ULONG *lineControlRegister = GetLineControlRegisterPtr(deviceContext);
        PSERIAL_PAIR_CHANNEL channel = deviceContext->PairChannel;

        if (channel != NULL) {
            PDEVICE_CONTEXT targets[MAX_CHANNEL_MEMBERS];
            ULONG targetCount;
            ULONG i;

            PairChannel_Lock(channel);
            InterlockedOr((LONG *)lineControlRegister, SERIAL_LCR_BREAK);
            targetCount = PairChannel_GetTargetsLocked(deviceContext, targets, MAX_CHANNEL_MEMBERS);
            for (i = 0; i < targetCount; i++) {
                targets[i]->CommErrors |= SERIAL_ERROR_BREAK;
                PairChannel_NotifyEvent(targets[i], SERIAL_EV_BREAK);
            }
            PairChannel_Unlock(channel);
        } else {
            InterlockedOr((LONG *)lineControlRegister, SERIAL_LCR_BREAK);
        }

        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_SERIAL_SET_BREAK_OFF:
    {
        ULONG *lineControlRegister = GetLineControlRegisterPtr(deviceContext);
        PSERIAL_PAIR_CHANNEL channel = deviceContext->PairChannel;

        if (channel != NULL) {
            PairChannel_Lock(channel);
            InterlockedAnd((LONG *)lineControlRegister, ~SERIAL_LCR_BREAK);
            QueueResumePendingWritesLocked(deviceContext);
            PairChannel_Unlock(channel);
        } else {
            InterlockedAnd((LONG *)lineControlRegister, ~SERIAL_LCR_BREAK);
        }

        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_SERIAL_IMMEDIATE_CHAR:
    {
        UCHAR immediateChar = 0;
        PSERIAL_PAIR_CHANNEL channel = deviceContext->PairChannel;

        status = RequestCopyToBuffer(Request, &immediateChar, sizeof(immediateChar));
        if (NT_SUCCESS(status) && channel != NULL) {
            PDEVICE_CONTEXT targets[MAX_CHANNEL_MEMBERS];
            ULONG targetCount;
            ULONG i;

            PairChannel_Lock(channel);
            targetCount = PairChannel_GetTargetsLocked(deviceContext, targets, MAX_CHANNEL_MEMBERS);
            for (i = 0; i < targetCount; i++) {
                PDEVICE_CONTEXT target = targets[i];
                PRING_BUFFER targetRxBuffer;

                if (targetCount > 1 && ReadNoFence(&target->IsOpen) == 0) {
                    continue;
                }

                targetRxBuffer = PairChannel_GetRxBuffer(target);
                if (targetRxBuffer != NULL) {
                    RingBufferWrite(targetRxBuffer, &immediateChar, sizeof(immediateChar));
                    QueueWakePeerReadsLocked(target, targetRxBuffer);
                }
            }
            PairChannel_Unlock(channel);
        }
        break;
    }

    case IOCTL_SERIAL_SET_XON:
    {
        if (deviceContext->PairChannel != NULL) {
            PairChannel_Lock(deviceContext->PairChannel);
            deviceContext->TxHeldByXoff = FALSE;
            QueueResumePendingWritesLocked(deviceContext);
            PairChannel_Unlock(deviceContext->PairChannel);
        } else {
            deviceContext->TxHeldByXoff = FALSE;
        }
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_SERIAL_SET_XOFF:
    {
        if (deviceContext->PairChannel != NULL) {
            PairChannel_Lock(deviceContext->PairChannel);
            deviceContext->TxHeldByXoff = TRUE;
            PairChannel_Unlock(deviceContext->PairChannel);
        } else {
            deviceContext->TxHeldByXoff = TRUE;
        }
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_SERIAL_SET_QUEUE_SIZE:
    case IOCTL_SERIAL_RESET_DEVICE:
        // 虚拟串口兼容性返回成功
        status = STATUS_SUCCESS;
        break;

    default:
        status = STATUS_INVALID_PARAMETER;
        break;
    }

    WdfRequestComplete(Request, status);
}

NTSTATUS
QueueProcessGetLineControl(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request
    )
{
    NTSTATUS                status;
    PDEVICE_CONTEXT         deviceContext;
    SERIAL_LINE_CONTROL     lineControl = {0};
    ULONG                   lineControlSnapshot;
    ULONG                   *lineControlRegister;

    deviceContext = QueueContext->DeviceContext;
    lineControlRegister = GetLineControlRegisterPtr(deviceContext);

    ASSERT(lineControlRegister);

    lineControlSnapshot = ReadNoFence((LONG *)lineControlRegister);

    // 数据位
    if ((lineControlSnapshot & SERIAL_DATA_MASK) == SERIAL_5_DATA) {
        lineControl.WordLength = 5;
    } else if ((lineControlSnapshot & SERIAL_DATA_MASK) == SERIAL_6_DATA) {
        lineControl.WordLength = 6;
    } else if ((lineControlSnapshot & SERIAL_DATA_MASK) == SERIAL_7_DATA) {
        lineControl.WordLength = 7;
    } else if ((lineControlSnapshot & SERIAL_DATA_MASK) == SERIAL_8_DATA) {
        lineControl.WordLength = 8;
    }

    // 校验位
    if ((lineControlSnapshot & SERIAL_PARITY_MASK) == SERIAL_NONE_PARITY) {
        lineControl.Parity = NO_PARITY;
    } else if ((lineControlSnapshot & SERIAL_PARITY_MASK) == SERIAL_ODD_PARITY) {
        lineControl.Parity = ODD_PARITY;
    } else if ((lineControlSnapshot & SERIAL_PARITY_MASK) == SERIAL_EVEN_PARITY) {
        lineControl.Parity = EVEN_PARITY;
    } else if ((lineControlSnapshot & SERIAL_PARITY_MASK) == SERIAL_MARK_PARITY) {
        lineControl.Parity = MARK_PARITY;
    } else if ((lineControlSnapshot & SERIAL_PARITY_MASK) == SERIAL_SPACE_PARITY) {
        lineControl.Parity = SPACE_PARITY;
    }

    // 停止位
    if (lineControlSnapshot & SERIAL_2_STOP) {
        if (lineControl.WordLength == 5) {
            lineControl.StopBits = STOP_BITS_1_5;
        } else {
            lineControl.StopBits = STOP_BITS_2;
        }
    } else {
        lineControl.StopBits = STOP_BIT_1;
    }

    status = RequestCopyFromBuffer(Request, (void*)&lineControl, sizeof(lineControl));
    return status;
}

NTSTATUS
QueueProcessSetLineControl(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request
    )
{
    NTSTATUS                status;
    PDEVICE_CONTEXT         deviceContext;
    SERIAL_LINE_CONTROL     lineControl = {0};
    ULONG                   *lineControlRegister;
    UCHAR                   lineControlData = 0;
    UCHAR                   lineControlStop = 0;
    UCHAR                   lineControlParity = 0;
    ULONG                   lineControlSnapshot;
    ULONG                   lineControlNew;
    ULONG                   lineControlPrevious;
    ULONG                   i;

    deviceContext = QueueContext->DeviceContext;
    lineControlRegister = GetLineControlRegisterPtr(deviceContext);

    ASSERT(lineControlRegister);

    status = RequestCopyToBuffer(Request, (void*)&lineControl, sizeof(lineControl));
    if (!NT_SUCCESS(status)) {
        return status;
    }

    // 数据位
    switch (lineControl.WordLength) {
    case 5:
        lineControlData = SERIAL_5_DATA;
        SetValidDataMask(deviceContext, 0x1f);
        break;
    case 6:
        lineControlData = SERIAL_6_DATA;
        SetValidDataMask(deviceContext, 0x3f);
        break;
    case 7:
        lineControlData = SERIAL_7_DATA;
        SetValidDataMask(deviceContext, 0x7f);
        break;
    case 8:
        lineControlData = SERIAL_8_DATA;
        SetValidDataMask(deviceContext, 0xff);
        break;
    default:
        return STATUS_INVALID_PARAMETER;
    }

    // 停止位
    switch (lineControl.StopBits) {
    case STOP_BIT_1:
        lineControlStop = SERIAL_1_STOP;
        break;
    case STOP_BITS_1_5:
        if (lineControlData != SERIAL_5_DATA) {
            return STATUS_INVALID_PARAMETER;
        }
        lineControlStop = SERIAL_1_5_STOP;
        break;
    case STOP_BITS_2:
        if (lineControlData == SERIAL_5_DATA) {
            return STATUS_INVALID_PARAMETER;
        }
        lineControlStop = SERIAL_2_STOP;
        break;
    default:
        return STATUS_INVALID_PARAMETER;
    }

    // 校验位
    switch (lineControl.Parity) {
    case NO_PARITY:
        lineControlParity = SERIAL_NONE_PARITY;
        break;
    case EVEN_PARITY:
        lineControlParity = SERIAL_EVEN_PARITY;
        break;
    case ODD_PARITY:
        lineControlParity = SERIAL_ODD_PARITY;
        break;
    case SPACE_PARITY:
        lineControlParity = SERIAL_SPACE_PARITY;
        break;
    case MARK_PARITY:
        lineControlParity = SERIAL_MARK_PARITY;
        break;
    default:
        return STATUS_INVALID_PARAMETER;
    }

    // 原子更新线控制寄存器
    i = 0;
    do {
        i++;
        if ((i & 0xf) == 0) {
            SwitchToThread();
        }

        lineControlSnapshot = ReadNoFence((LONG *)lineControlRegister);

        lineControlNew = (lineControlSnapshot & SERIAL_LCR_BREAK) |
                        (lineControlData | lineControlParity | lineControlStop);

        lineControlPrevious = InterlockedCompareExchange(
                      (LONG *) lineControlRegister,
                       lineControlNew,
                       lineControlSnapshot);

    } while (lineControlPrevious != lineControlSnapshot);

    return STATUS_SUCCESS;
}
