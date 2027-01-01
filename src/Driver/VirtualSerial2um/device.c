/*++

Copyright (C) Microsoft Corporation, All Rights Reserved.

Module Name:

    Device.c

Abstract:

    This module contains the implementation of the VirtualSerial sample
    driver's device callback object.

    The VirtualSerial sample device does very little.  It does not implement
    either of the PNP interfaces so once the device is setup, it won't ever get
    any callbacks until the device is removed.

Environment:

    Windows Driver Framework

--*/

#include "internal.h"

NTSTATUS
DeviceCreate(
    _In_  WDFDRIVER         Driver,
    _In_  PWDFDEVICE_INIT   DeviceInit,
    _Out_ PDEVICE_CONTEXT   *DeviceContext
    )
/*++

  Routine Description:

    This method creates and initializs an instance of the VirtualSerial driver's
    device callback object.

  Arguments:

    FxDeviceInit - the settings for the device.

    Device - a location to store the referenced pointer to the device object.

  Return Value:

    Status

--*/
{
    NTSTATUS                status;
    WDF_OBJECT_ATTRIBUTES   deviceAttributes;
    WDF_OBJECT_ATTRIBUTES   requestAttributes;
    WDF_OBJECT_ATTRIBUTES   fileAttributes;
    WDFDEVICE               device;
    PDEVICE_CONTEXT         deviceContext;
    WDF_FILEOBJECT_CONFIG   fileConfig;
    UNREFERENCED_PARAMETER  (Driver);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(
                            &deviceAttributes,
                            DEVICE_CONTEXT);

    deviceAttributes.SynchronizationScope = WdfSynchronizationScopeDevice;
    deviceAttributes.EvtCleanupCallback   = EvtDeviceCleanup;

    // 为所有 I/O 请求挂载默认上下文，用于跟踪分片写入进度
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(
                            &requestAttributes,
                            REQUEST_CONTEXT);
    WdfDeviceInitSetRequestAttributes(DeviceInit, &requestAttributes);

    // 配置文件对象生命周期回调：通过 EvtDeviceFileCreate 实现串口独占访问，关闭时自动撤回未决请求
    WDF_FILEOBJECT_CONFIG_INIT(
                            &fileConfig,
                            EvtDeviceFileCreate,
                            EvtFileClose,
                            EvtFileCleanup);

    // 为文件对象挂载上下文，用于区分只读监控通道与普通独占串口句柄
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(
                            &fileAttributes,
                            FILE_CONTEXT);

    WdfDeviceInitSetFileObjectConfig(
                            DeviceInit,
                            &fileConfig,
                            &fileAttributes);

    status = WdfDeviceCreate(&DeviceInit,
                            &deviceAttributes,
                            &device);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: WdfDeviceCreate failed 0x%x", status);
        return status;
    }

    deviceContext = GetDeviceContext(device);
    deviceContext->Device = device;

    // 初始化默认串口参数、流控与特殊字符默认值（避免 XonLim 65536 截断为 16 位 WORD 的 0）
    deviceContext->BaudRate                  = 115200;
    deviceContext->LineControlRegister       = SERIAL_8_DATA | SERIAL_1_STOP | SERIAL_NONE_PARITY;
    deviceContext->ValidDataMask             = 0xFF;
    deviceContext->ModemControlRegister      = SERIAL_MCR_DTR | SERIAL_MCR_RTS;

    deviceContext->HandFlow.ControlHandShake = SERIAL_DTR_CONTROL;
    deviceContext->HandFlow.FlowReplace      = SERIAL_RTS_CONTROL;
    deviceContext->HandFlow.XonLimit         = 16384;
    deviceContext->HandFlow.XoffLimit        = 16384;

    deviceContext->SpecialChars.XonChar      = 0x11;
    deviceContext->SpecialChars.XoffChar     = 0x13;

    // 分配每端口独立接收环形缓冲区 (128KB)
    deviceContext->RxRawBuffer = (PBYTE)HeapAlloc(
        GetProcessHeap(),
        HEAP_ZERO_MEMORY,
        PAIR_BUFFER_SIZE
    );
    if (deviceContext->RxRawBuffer == NULL) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: Failed to allocate per-device RxRawBuffer");
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    RingBufferInitialize(&deviceContext->RxBuffer, deviceContext->RxRawBuffer, PAIR_BUFFER_SIZE);

    *DeviceContext = deviceContext;

    return status;
}


NTSTATUS
DeviceConfigure(
    _In_  PDEVICE_CONTEXT   DeviceContext
    )
/*++

  Routine Description:

    This method is called after the device callback object has been initialized
    and returned to the driver.  It would setup the device's queues and their
    corresponding callback objects.

  Arguments:

    FxDevice - the framework device object for which we're handling events.

  Return Value:

    status

--*/
{
    NTSTATUS                status;
    WDFDEVICE               device = DeviceContext->Device;
    WDFKEY                  key = NULL;
    LPGUID                  guid;
    errno_t                 errorNo;
    
    DECLARE_CONST_UNICODE_STRING(portName,          REG_VALUENAME_PORTNAME);
    DECLARE_CONST_UNICODE_STRING(bridgePortName,    L"BridgePortName");
    DECLARE_CONST_UNICODE_STRING(pairIdValName,     L"PairId");
    DECLARE_CONST_UNICODE_STRING(pairRoleValName,   L"PairRole");
    DECLARE_CONST_UNICODE_STRING(channelTypeName,   L"ChannelType");
    DECLARE_CONST_UNICODE_STRING(emulateBaudName,   L"EmulateBaudRate");
    DECLARE_CONST_UNICODE_STRING(physicalPortName,  L"PhysicalPort");
    DECLARE_UNICODE_STRING_SIZE (comPort,           32);
    DECLARE_UNICODE_STRING_SIZE (physicalPortVal,   32);
    DECLARE_UNICODE_STRING_SIZE (symbolicLinkName,  SYMBOLIC_LINK_NAME_LENGTH);
    ULONG                   pairId = 1;
    ULONG                   pairRole = PAIR_ROLE_A;
    ULONG                   channelType = CHANNEL_TYPE_PAIR;
    ULONG                   emulateBaud = 0;
    BOOLEAN                 isInternalBridge = FALSE;

#ifdef _FAKE_MODEM
    guid = (LPGUID) &GUID_DEVINTERFACE_MODEM;
#else
    guid = (LPGUID) &GUID_DEVINTERFACE_COMPORT;
#endif

    // 先打开设备注册表键，判断是否属于无 COM 编号的内部物理桥接节点
    status = WdfDeviceOpenRegistryKey(
                            device,
                            PLUGPLAY_REGKEY_DEVICE,
                            KEY_QUERY_VALUE,
                            WDF_NO_OBJECT_ATTRIBUTES,
                            &key);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: Failed to retrieve device hardware key root");
        goto Exit;
    }

    // 优先读取 BridgePortName（内部桥接节点专用符号名，如 VSERIAL_BR_4_0）
    if (NT_SUCCESS(WdfRegistryQueryUnicodeString(key, &bridgePortName, NULL, &comPort)) &&
        comPort.Length > 0) {
        isInternalBridge = TRUE;
    } else {
        status = WdfRegistryQueryUnicodeString(
                                key,
                                &portName,
                                NULL,
                                &comPort);
        if (!NT_SUCCESS(status)) {
            Trace(TRACE_LEVEL_ERROR,
                "Error: Failed to read PortName or BridgePortName");
            goto Exit;
        }
    }

    // 仅普通虚拟串口注册 GUID_DEVINTERFACE_COMPORT，避免 Qt/VOFA+/串口助手枚举到内部桥接节点
    if (!isInternalBridge) {
        status = WdfDeviceCreateDeviceInterface(
                                device,
                                guid,
                                NULL);
        if (!NT_SUCCESS(status)) {
            Trace(TRACE_LEVEL_ERROR,
                "Error: Cannot create device interface");
            goto Exit;
        }
    }

    // 读取通道 ID、角色、拓扑类型、波特率仿真开关及物理桥接标记（缺省值兼容旧版）
    WdfRegistryQueryULong(key, &pairIdValName, &pairId);
    WdfRegistryQueryULong(key, &pairRoleValName, &pairRole);
    WdfRegistryQueryULong(key, &channelTypeName, &channelType);
    WdfRegistryQueryULong(key, &emulateBaudName, &emulateBaud);
    if (NT_SUCCESS(WdfRegistryQueryUnicodeString(key, &physicalPortName, NULL, &physicalPortVal)) &&
        physicalPortVal.Length > 0) {
        isInternalBridge = TRUE;
    }
    DeviceContext->EmulateBaudRate = (emulateBaud != 0);

    wcsncpy_s(DeviceContext->PortName,
              sizeof(DeviceContext->PortName) / sizeof(WCHAR),
              comPort.Buffer,
              _TRUNCATE);

    // 关闭设备注册表句柄
    WdfRegistryClose(key);
    key = NULL;

    //
    // Manually create the symbolic link name. Length is the length in
    // bytes not including the NULL terminator.
    //
    // 6054 and 26035 are code analysis warnings that comPort.Buffer might
    // not be NULL terminated, while we know that they are. 
    //
    #pragma warning(suppress: 6054 26035)
    symbolicLinkName.Length = (USHORT)((wcslen(comPort.Buffer) * sizeof(wchar_t))
                                + sizeof(SYMBOLIC_LINK_NAME_PREFIX) - sizeof(UNICODE_NULL));
                                
    if (symbolicLinkName.Length >= symbolicLinkName.MaximumLength) {
        
        Trace(TRACE_LEVEL_ERROR, "Error: Buffer overflow when creating COM port name. Size"
            " is %d, buffer length is %d", symbolicLinkName.Length, symbolicLinkName.MaximumLength);
        status = STATUS_BUFFER_OVERFLOW;
        goto Exit;
    }
        
    errorNo = wcscpy_s(symbolicLinkName.Buffer,
                       SYMBOLIC_LINK_NAME_LENGTH,
                       SYMBOLIC_LINK_NAME_PREFIX);
                            
    if (errorNo != 0) {
        Trace(TRACE_LEVEL_ERROR, 
              "Failed to copy %ws to buffer with error %d",
              SYMBOLIC_LINK_NAME_PREFIX, errorNo);
        status = STATUS_INVALID_PARAMETER;
        goto Exit;
    }
        
    errorNo = wcscat_s(symbolicLinkName.Buffer,
                       SYMBOLIC_LINK_NAME_LENGTH,
                       comPort.Buffer);
                            
    if (errorNo != 0) {
        Trace(TRACE_LEVEL_ERROR, 
              "Failed to copy %ws to buffer with error %d",
              comPort.Buffer, errorNo);
        status = STATUS_INVALID_PARAMETER;
        goto Exit;
    }
                                
    //
    // Create symbolic link
    //
    status = WdfDeviceCreateSymbolicLink(
                            device,
                            &symbolicLinkName);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: Cannot create symbolic link %ws", symbolicLinkName.Buffer);
        goto Exit;
    }

    status = DeviceGetPdoName(DeviceContext);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }

    // 内部物理串口桥接节点不写入 DEVICEMAP\SERIALCOMM，避免暴露给第三方串口软件枚举列表
    if (!isInternalBridge) {
        status = DeviceWriteLegacyHardwareKey(
                                DeviceContext->PdoName,
                                comPort.Buffer,
                                DeviceContext->Device);
        if (NT_SUCCESS(status)) {
            DeviceContext->CreatedLegacyHardwareKey = TRUE;
        }
    } else {
        WDF_DEVICE_PNP_CAPABILITIES pnpCaps;
        WDF_DEVICE_STATE deviceState;

        WDF_DEVICE_PNP_CAPABILITIES_INIT(&pnpCaps);
        pnpCaps.NoDisplayInUI = WdfTrue;
        WdfDeviceSetPnpCapabilities(device, &pnpCaps);

        WDF_DEVICE_STATE_INIT(&deviceState);
        deviceState.DontDisplayInUI = WdfTrue;
        WdfDeviceSetDeviceState(device, &deviceState);

        Trace(TRACE_LEVEL_INFO,
            "DeviceConfigure: Internal bridge node %ws (PhysicalPort=%ws), hidden from SERIALCOMM and Device Manager UI",
            comPort.Buffer, physicalPortVal.Buffer);
    }

    status = QueueCreate(DeviceContext);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }

    // 注册设备至通用多端口通道管理器
    status = PairManager_RegisterDevice(DeviceContext, pairId, pairRole, channelType);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: PairManager_RegisterDevice failed 0x%x", status);
        goto Exit;
    }

Exit:
    if (key != NULL) {
        WdfRegistryClose(key);
        key = NULL;
    }
    return status;
}


NTSTATUS
DeviceGetPdoName(
    _In_  PDEVICE_CONTEXT   DeviceContext
    )
{
    NTSTATUS                status;
    WDFDEVICE               device = DeviceContext->Device;
    WDF_OBJECT_ATTRIBUTES   attributes;
    WDFMEMORY               memory;

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = device;

    status = WdfDeviceAllocAndQueryProperty(
                            device,
                            DevicePropertyPhysicalDeviceObjectName,
                            NonPagedPoolNx,
                            &attributes,
                            &memory);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: Failed to query PDO name");
        goto Exit;
    }

    DeviceContext->PdoName = (PWCHAR) WdfMemoryGetBuffer(memory, NULL);
    Trace(TRACE_LEVEL_ERROR,
            "PDO Name is %ws", DeviceContext->PdoName);

Exit:
    return status;
}


NTSTATUS
DeviceWriteLegacyHardwareKey(
    _In_  PWSTR             PdoName,
    _In_  PWSTR             ComPort,
    _In_  WDFDEVICE         Device
    )
{
    WDFKEY                  key = NULL;
    NTSTATUS                status;
    UNICODE_STRING          pdoString = {0};
    UNICODE_STRING          comPort = {0};
    
    DECLARE_CONST_UNICODE_STRING(deviceSubkey, SERIAL_DEVICE_MAP);
                
    RtlInitUnicodeString(&pdoString, PdoName);  
    RtlInitUnicodeString(&comPort, ComPort);
   
    status = WdfDeviceOpenDevicemapKey(Device,
                                       &deviceSubkey,
                                       KEY_SET_VALUE,
                                       WDF_NO_OBJECT_ATTRIBUTES,
                                       &key);
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: Failed to open DEVICEMAP\\SERIALCOMM key 0x%x", status);
        goto exit;
    }
    
    status = WdfRegistryAssignUnicodeString(key,
                                            &pdoString,
                                            &comPort);
                                            
    if (!NT_SUCCESS(status)) {
        Trace(TRACE_LEVEL_ERROR,
            "Error: Failed to write to DEVICEMAP\\SERIALCOMM key 0x%x", status);
        goto exit;
    }                                 

exit:

    if (key != NULL) {
        WdfRegistryClose(key);
        key = NULL;
    }

    return status;
}


VOID
EvtDeviceCleanup(
    _In_  WDFOBJECT         Object
    )
{
    WDFDEVICE               device = (WDFDEVICE) Object;
    PDEVICE_CONTEXT         deviceContext = GetDeviceContext(device);
    NTSTATUS                status;
    WDFKEY                  key = NULL;
    UNICODE_STRING          pdoString = {0};
    
    DECLARE_CONST_UNICODE_STRING(deviceSubkey, SERIAL_DEVICE_MAP);

    // 从通用多端口通道管理器中注销并释放独立接收缓冲区
    PairManager_UnregisterDevice(deviceContext);
    if (deviceContext->RxRawBuffer != NULL) {
        HeapFree(GetProcessHeap(), 0, deviceContext->RxRawBuffer);
        deviceContext->RxRawBuffer = NULL;
    }

    if (deviceContext->CreatedLegacyHardwareKey == TRUE) {
    
        RtlInitUnicodeString(&pdoString, deviceContext->PdoName);
    
        status = WdfDeviceOpenDevicemapKey(device,
                                           &deviceSubkey,
                                           KEY_SET_VALUE,
                                           WDF_NO_OBJECT_ATTRIBUTES,
                                           &key);
                                           
        if (!NT_SUCCESS(status)) {
            Trace(TRACE_LEVEL_ERROR,
                "Error: Failed to open DEVICEMAP\\SERIALCOMM key 0x%x", status);
            goto exit;
        }
        
        status = WdfRegistryRemoveValue(key,
                                        &pdoString);
        if (!NT_SUCCESS(status)) {
            Trace(TRACE_LEVEL_ERROR,
                "Error: Failed to delete %S key, 0x%x", pdoString.Buffer, status);  
            goto exit;
        }
    }
        
exit:

    if (key != NULL) {
        WdfRegistryClose(key);
        key = NULL;
    }

    return;
}


ULONG
GetBaudRate(
    _In_  PDEVICE_CONTEXT   DeviceContext
    )
{
    return DeviceContext->BaudRate;
}

VOID
SetBaudRate(
    _In_  PDEVICE_CONTEXT   DeviceContext,
    _In_  ULONG             BaudRate
    )
{
    DeviceContext->BaudRate = BaudRate;
}

ULONG *
GetModemControlRegisterPtr(
    _In_  PDEVICE_CONTEXT   DeviceContext
    )
{
    return &DeviceContext->ModemControlRegister;
}

ULONG *
GetFifoControlRegisterPtr(
    _In_  PDEVICE_CONTEXT   DeviceContext
    )
{
    return &DeviceContext->FifoControlRegister;
}

ULONG *
GetLineControlRegisterPtr(
    _In_  PDEVICE_CONTEXT   DeviceContext
    )
{
    return &DeviceContext->LineControlRegister;
}

VOID
SetValidDataMask(
    _In_  PDEVICE_CONTEXT   DeviceContext,
    _In_  UCHAR             Mask
    )
{
    DeviceContext->ValidDataMask = Mask;
}

VOID
SetTimeouts(
    _In_  PDEVICE_CONTEXT   DeviceContext,
    _In_  SERIAL_TIMEOUTS   Timeouts
    )
{
    DeviceContext->Timeouts = Timeouts;
}

VOID
GetTimeouts(
    _In_  PDEVICE_CONTEXT   DeviceContext,
    _Out_ SERIAL_TIMEOUTS   *Timeouts
    )
{
    *Timeouts = DeviceContext->Timeouts;
}

static
BOOLEAN
IsMonitorFileName(
    _In_opt_ PUNICODE_STRING FileName
    )
{
    const WCHAR kMonitorWithSlash[] = L"\\monitor";
    const WCHAR kMonitorPlain[] = L"monitor";
    USHORT charCount;

    if (FileName == NULL || FileName->Buffer == NULL || FileName->Length == 0) {
        return FALSE;
    }

    charCount = FileName->Length / sizeof(WCHAR);
    if (charCount == (sizeof(kMonitorWithSlash) / sizeof(WCHAR) - 1) &&
        _wcsnicmp(FileName->Buffer, kMonitorWithSlash, charCount) == 0) {
        return TRUE;
    }

    if (charCount == (sizeof(kMonitorPlain) / sizeof(WCHAR) - 1) &&
        _wcsnicmp(FileName->Buffer, kMonitorPlain, charCount) == 0) {
        return TRUE;
    }

    return FALSE;
}

VOID
EvtDeviceFileCreate(
    _In_  WDFDEVICE         Device,
    _In_  WDFREQUEST        Request,
    _In_  WDFFILEOBJECT     FileObject
    )
{
    PDEVICE_CONTEXT deviceContext = GetDeviceContext(Device);
    PFILE_CONTEXT fileContext = GetFileContext(FileObject);
    PUNICODE_STRING fileName = WdfFileObjectGetFileName(FileObject);

    // 识别只读监控子路径 (\\.\COMx\monitor)，不占用独占锁
    if (IsMonitorFileName(fileName)) {
        fileContext->IsMonitor = TRUE;
        Trace(TRACE_LEVEL_INFO, "EvtDeviceFileCreate: Monitor handle opened for port %ws",
              deviceContext->PortName);
        WdfRequestComplete(Request, STATUS_SUCCESS);
        return;
    }

    fileContext->IsMonitor = FALSE;

    // 原子独占控制：同一 COM 端口已被打开时，拒绝后续重复打开并返回 STATUS_ACCESS_DENIED
    if (InterlockedCompareExchange(&deviceContext->IsOpen, 1, 0) != 0) {
        Trace(TRACE_LEVEL_INFO, "EvtDeviceFileCreate: Port %ws already open, denying access",
              deviceContext->PortName);
        WdfRequestComplete(Request, STATUS_ACCESS_DENIED);
        return;
    }

    deviceContext->ActiveFileObject = FileObject;
    deviceContext->LastPaceTickMs = GetTickCount64();
    deviceContext->TxBitBudget = 0;
    Trace(TRACE_LEVEL_INFO, "EvtDeviceFileCreate: Port %ws opened exclusively by FileObject 0x%p",
          deviceContext->PortName, FileObject);
    WdfRequestComplete(Request, STATUS_SUCCESS);
}

VOID
EvtFileCleanup(
    _In_  WDFFILEOBJECT     FileObject
    )
{
    WDFDEVICE       device = WdfFileObjectGetDevice(FileObject);
    PDEVICE_CONTEXT deviceContext = GetDeviceContext(device);
    PFILE_CONTEXT   fileContext = GetFileContext(FileObject);
    WDFREQUEST      req;

    // 监控句柄或被独占拒绝的文件对象清理时不得影响当前活跃会话
    if (fileContext->IsMonitor || deviceContext->ActiveFileObject != FileObject) {
        return;
    }

    Trace(TRACE_LEVEL_INFO, "EvtFileCleanup: FileObject 0x%p closing, cleaning up queues", FileObject);

    // 文件句柄关闭时，安全取消并完成挂在该队列上的未决 WaitMask 请求
    if (deviceContext->WaitMaskQueue != NULL) {
        while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(deviceContext->WaitMaskQueue, &req))) {
            WdfRequestComplete(req, STATUS_CANCELLED);
        }
    }

    // 安全取消并完成挂在该队列上的未决读取请求，并停止读超时定时器
    if (deviceContext->ReadTimeoutTimer != NULL) {
        WdfTimerStop(deviceContext->ReadTimeoutTimer, FALSE);
    }
    if (deviceContext->ReadQueue != NULL) {
        while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(deviceContext->ReadQueue, &req))) {
            WdfRequestComplete(req, STATUS_CANCELLED);
        }
    }

    // 安全取消并完成挂在该队列上的未决写请求，并停止写超时与波特率节流定时器
    if (deviceContext->BaudPaceTimer != NULL) {
        WdfTimerStop(deviceContext->BaudPaceTimer, FALSE);
    }
    if (deviceContext->WriteTimeoutTimer != NULL) {
        WdfTimerStop(deviceContext->WriteTimeoutTimer, FALSE);
    }
    if (deviceContext->WriteQueue != NULL) {
        while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(deviceContext->WriteQueue, &req))) {
            WdfRequestComplete(req, STATUS_CANCELLED);
        }
    }

    // 重置流控暂停、Break 与错误状态，避免下次打开端口时残留旧状态
    InterlockedAnd((LONG *)&deviceContext->LineControlRegister, ~SERIAL_LCR_BREAK);
    deviceContext->CommErrors = 0;
    deviceContext->TxHeldByXoff = FALSE;
    deviceContext->AutoRtsDeasserted = FALSE;
    deviceContext->AutoDtrDeasserted = FALSE;
    deviceContext->AutoXoffSent = FALSE;
}

VOID
EvtFileClose(
    _In_  WDFFILEOBJECT     FileObject
    )
{
    WDFDEVICE       device = WdfFileObjectGetDevice(FileObject);
    PDEVICE_CONTEXT deviceContext = GetDeviceContext(device);
    PFILE_CONTEXT   fileContext = GetFileContext(FileObject);

    if (fileContext->IsMonitor) {
        return;
    }

    // 仅当前持有独占权的文件对象关闭时，释放独占占用标志
    if (deviceContext->ActiveFileObject == FileObject) {
        deviceContext->ActiveFileObject = NULL;
        InterlockedExchange(&deviceContext->IsOpen, 0);
        Trace(TRACE_LEVEL_INFO, "EvtFileClose: Port %ws released by FileObject 0x%p",
              deviceContext->PortName, FileObject);
    }
}

