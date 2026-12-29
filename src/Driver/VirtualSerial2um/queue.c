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
    PDEVICE_CONTEXT peerDevice;
    PRING_BUFFER rxBuffer;
    size_t freeSpace = 0;
    size_t usedData = 0;
    size_t xoffLimit;
    size_t xonLimit;
    BOOLEAN modemChanged = FALSE;
    BOOLEAN rtsHandshake;
    BOOLEAN dtrHandshake;
    BOOLEAN autoReceive;

    if (ReceiverDevice == NULL || ReceiverDevice->PairChannel == NULL) {
        return;
    }

    channel = ReceiverDevice->PairChannel;
    rxBuffer = PairChannel_GetRxBuffer(ReceiverDevice);
    if (rxBuffer == NULL) {
        return;
    }

    peerDevice = (ReceiverDevice->PairRole == PAIR_ROLE_A) ? channel->DeviceB : channel->DeviceA;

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
        if (peerDevice != NULL) {
            peerDevice->TxHeldByXoff = FALSE;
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
            if (peerDevice != NULL && (peerDevice->HandFlow.FlowReplace & SERIAL_AUTO_TRANSMIT)) {
                peerDevice->TxHeldByXoff = TRUE;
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
            if (peerDevice != NULL) {
                peerDevice->TxHeldByXoff = FALSE;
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
VOID
QueuePushBytesToPeerLocked(
    _In_  PDEVICE_CONTEXT   SourceDevice,
    _In_  PUCHAR            Data,
    _In_  size_t            DataLength,
    _Out_ size_t           *BytesConsumed
    )
{
    PSERIAL_PAIR_CHANNEL channel = SourceDevice->PairChannel;
    PRING_BUFFER txBuffer;
    PDEVICE_CONTEXT peerDevice;
    size_t consumed = 0;
    BOOLEAN scanPeerXonXoff;
    UCHAR xonChar = 0;
    UCHAR xoffChar = 0;

    *BytesConsumed = 0;
    if (channel == NULL || Data == NULL || DataLength == 0) {
        return;
    }

    txBuffer = PairChannel_GetTxBuffer(SourceDevice);
    if (txBuffer == NULL) {
        return;
    }

    peerDevice = (SourceDevice->PairRole == PAIR_ROLE_A) ? channel->DeviceB : channel->DeviceA;
    scanPeerXonXoff = (peerDevice != NULL && (peerDevice->HandFlow.FlowReplace & SERIAL_AUTO_TRANSMIT));
    if (scanPeerXonXoff) {
        xonChar = peerDevice->SpecialChars.XonChar;
        xoffChar = peerDevice->SpecialChars.XoffChar;
    }

    while (consumed < DataLength) {
        size_t availableSpace = 0;
        size_t wroteAny = 0;

        RingBufferGetAvailableSpace(txBuffer, &availableSpace);

        if (scanPeerXonXoff) {
            UCHAR chunkBuf[256];
            size_t chunkLen = 0;

            while (consumed < DataLength) {
                UCHAR ch = Data[consumed];

                // 识别对端配置的软件流控字符（仅在非 0 时拦截）
                if (xoffChar != 0 && ch == xoffChar) {
                    if (chunkLen > 0) {
                        RingBufferWrite(txBuffer, chunkBuf, chunkLen);
                        wroteAny += chunkLen;
                        availableSpace -= chunkLen;
                        chunkLen = 0;
                    }
                    peerDevice->TxHeldByXoff = TRUE;
                    consumed++;
                    continue;
                }
                if (xonChar != 0 && ch == xonChar) {
                    if (chunkLen > 0) {
                        RingBufferWrite(txBuffer, chunkBuf, chunkLen);
                        wroteAny += chunkLen;
                        availableSpace -= chunkLen;
                        chunkLen = 0;
                    }
                    peerDevice->TxHeldByXoff = FALSE;
                    consumed++;
                    continue;
                }

                if (availableSpace == 0) {
                    break;
                }

                chunkBuf[chunkLen++] = ch;
                consumed++;

                if (chunkLen == sizeof(chunkBuf) || chunkLen == availableSpace) {
                    RingBufferWrite(txBuffer, chunkBuf, chunkLen);
                    wroteAny += chunkLen;
                    availableSpace -= chunkLen;
                    chunkLen = 0;
                }
            }

            if (chunkLen > 0) {
                RingBufferWrite(txBuffer, chunkBuf, chunkLen);
                wroteAny += chunkLen;
            }
        } else {
            size_t remaining = DataLength - consumed;
            size_t toWrite = (availableSpace < remaining) ? availableSpace : remaining;
            if (toWrite > 0) {
                RingBufferWrite(txBuffer, Data + consumed, toWrite);
                consumed += toWrite;
                wroteAny = toWrite;
            }
        }

        if (wroteAny == 0) {
            // 未写入任何普通数据，说明环形缓冲已满（若前面只消费了 XON/XOFF，则退出等待）
            break;
        }

        if (peerDevice != NULL) {
            size_t spaceBeforeWake = 0;
            size_t spaceAfterWake = 0;

            RingBufferGetAvailableSpace(txBuffer, &spaceBeforeWake);
            QueueWakePeerReadsLocked(peerDevice, txBuffer);
            RingBufferGetAvailableSpace(txBuffer, &spaceAfterWake);

            // 若还有剩余字节且对端挂起的读请求腾出了空间，继续循环写入
            if (consumed < DataLength && spaceAfterWake == 0 && spaceAfterWake == spaceBeforeWake) {
                break;
            }
        } else {
            break;
        }
    }

    if (peerDevice != NULL) {
        QueueUpdateRxAutoFlowControlLocked(peerDevice);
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
    PRING_BUFFER txBuffer;
    BOOLEAN didProgress = FALSE;

    if (channel == NULL || SourceDevice->WriteQueue == NULL) {
        return FALSE;
    }

    txBuffer = PairChannel_GetTxBuffer(SourceDevice);
    if (txBuffer == NULL) {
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
        BOOLEAN progressA = FALSE;
        BOOLEAN progressB = FALSE;

        if (channel->DeviceA != NULL) {
            progressA = QueueDrainDeviceWritesLocked(channel->DeviceA);
        }
        if (channel->DeviceB != NULL) {
            progressB = QueueDrainDeviceWritesLocked(channel->DeviceB);
        }

        if (!progressA && !progressB) {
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
    PDEVICE_CONTEXT         peerDevice;
    ULONG                   queueRequests = 0;
    ULONG                   holdReasons = 0;
    size_t                  consumed = 0;
    SERIAL_TIMEOUTS         timeouts = {0};
    ULONGLONG               totalTimeoutMs = 0;

    if (Length == 0) {
        WdfRequestCompleteWithInformation(Request, STATUS_SUCCESS, 0);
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

        // 若刚刚推送的数据里包含对端 XON，顺便尝试唤醒对端挂起的写请求
        peerDevice = (deviceContext->PairRole == PAIR_ROLE_A) ? channel->DeviceB : channel->DeviceA;
        if (peerDevice != NULL) {
            QueueResumePendingWritesLocked(peerDevice);
        }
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
        PDEVICE_CONTEXT peerDevice;

        // 缓冲区有数据，立即读取并在释放锁前更新接收水位与唤醒对端背压写请求
        status = RingBufferRead(rxBuffer, (BYTE*)readBuffer, Length, &bytesCopied);
        QueueUpdateRxAutoFlowControlLocked(deviceContext);

        peerDevice = (deviceContext->PairRole == PAIR_ROLE_A) ? channel->DeviceB : channel->DeviceA;
        if (peerDevice != NULL) {
            QueueResumePendingWritesLocked(peerDevice);
        }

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
                PDEVICE_CONTEXT peerDevice;
                PairChannel_Lock(deviceContext->PairChannel);
                if (purgeMask & SERIAL_PURGE_RXCLEAR) {
                    PRING_BUFFER rxBuf = PairChannel_GetRxBuffer(deviceContext);
                    if (rxBuf != NULL) {
                        RingBufferInitialize(rxBuf, rxBuf->Base, rxBuf->Size);
                    }
                    QueueUpdateRxAutoFlowControlLocked(deviceContext);
                    peerDevice = (deviceContext->PairRole == PAIR_ROLE_A)
                        ? deviceContext->PairChannel->DeviceB
                        : deviceContext->PairChannel->DeviceA;
                    if (peerDevice != NULL) {
                        QueueResumePendingWritesLocked(peerDevice);
                    }
                }
                if (purgeMask & SERIAL_PURGE_TXCLEAR) {
                    PRING_BUFFER txBuf = PairChannel_GetTxBuffer(deviceContext);
                    if (txBuf != NULL) {
                        RingBufferInitialize(txBuf, txBuf->Base, txBuf->Size);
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
                PDEVICE_CONTEXT peerDevice;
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

                peerDevice = (deviceContext->PairRole == PAIR_ROLE_A)
                    ? deviceContext->PairChannel->DeviceB
                    : deviceContext->PairChannel->DeviceA;
                if (peerDevice != NULL) {
                    QueueResumePendingWritesLocked(peerDevice);
                }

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
        status = RequestCopyFromBuffer(Request, &perfStats, sizeof(perfStats));
        break;
    }

    case IOCTL_SERIAL_CLEAR_STATS:
    case IOCTL_SERIAL_LSRMST_INSERT:
    case IOCTL_SERIAL_XOFF_COUNTER:
        status = STATUS_SUCCESS;
        break;

    case IOCTL_SERIAL_SET_BREAK_ON:
    {
        ULONG *lineControlRegister = GetLineControlRegisterPtr(deviceContext);
        PSERIAL_PAIR_CHANNEL channel = deviceContext->PairChannel;

        if (channel != NULL) {
            PDEVICE_CONTEXT peerDevice;
            PairChannel_Lock(channel);
            InterlockedOr((LONG *)lineControlRegister, SERIAL_LCR_BREAK);
            peerDevice = (deviceContext->PairRole == PAIR_ROLE_A) ? channel->DeviceB : channel->DeviceA;
            if (peerDevice != NULL) {
                peerDevice->CommErrors |= SERIAL_ERROR_BREAK;
                PairChannel_NotifyEvent(peerDevice, SERIAL_EV_BREAK);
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
            PRING_BUFFER txBuffer;
            PDEVICE_CONTEXT peerDevice;

            PairChannel_Lock(channel);
            txBuffer = PairChannel_GetTxBuffer(deviceContext);
            if (txBuffer != NULL) {
                RingBufferWrite(txBuffer, &immediateChar, sizeof(immediateChar));
            }

            peerDevice = (deviceContext->PairRole == PAIR_ROLE_A) ? channel->DeviceB : channel->DeviceA;
            if (peerDevice != NULL && txBuffer != NULL) {
                WDFREQUEST peerReadRequest;
                size_t availableData = 0;

                RingBufferGetAvailableData(txBuffer, &availableData);
                if (availableData > 0 &&
                    NT_SUCCESS(WdfIoQueueRetrieveNextRequest(peerDevice->ReadQueue, &peerReadRequest))) {
                    WDFMEMORY peerOutMemory;
                    NTSTATUS memStatus = WdfRequestRetrieveOutputMemory(peerReadRequest, &peerOutMemory);
                    if (NT_SUCCESS(memStatus)) {
                        size_t reqBufSize = 0;
                        PVOID pPeerBuf = WdfMemoryGetBuffer(peerOutMemory, &reqBufSize);
                        size_t bytesCopied = 0;

                        RingBufferRead(txBuffer, (BYTE*)pPeerBuf, reqBufSize, &bytesCopied);
                        WdfRequestCompleteWithInformation(peerReadRequest, STATUS_SUCCESS, bytesCopied);

                        if (peerDevice->ReadTimeoutTimer != NULL) {
                            WdfTimerStop(peerDevice->ReadTimeoutTimer, FALSE);
                        }
                    } else {
                        WdfRequestComplete(peerReadRequest, memStatus);
                    }
                }

                PairChannel_NotifyEvent(peerDevice, SERIAL_EV_RXCHAR);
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
