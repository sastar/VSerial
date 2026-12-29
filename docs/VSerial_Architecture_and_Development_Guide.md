# VSerial: 基于 UMDF 2.0 的成对虚拟串口系统架构与开发指南

> 本文档用于指导基于微软官方 `VirtualSerial2` 驱动示例，开发一套类似 **com0com**（Null-Modem 仿真器）的虚拟串口对驱动系统与配套命令行管理程序（CLI）。

---

## 一、项目背景与核心目标

### 1.1 现状与目标
* **原始示例 (VirtualSerial2)**：是一个单一虚拟串口设备，内部使用 `RingBuffer` 实现了**单端自环回显 (Loopback)** 功能（即向端口写什么，本端口就读回什么）。
* **目标系统 (VSerial)**：改造为类似 **com0com** 的**成对虚拟串口 (Virtual COM Port Pair)** 系统：
  * 支持端口成对创建（例如 `COM10` $\leftrightarrow$ `COM11`）。
  * 向 `COM10` 写入数据，自动从 `COM11` 读取；反之亦然。
  * 模拟零调制解调器（Null-Modem）硬件流控线联锁（RTS/CTS、DTR/DSR）。
  * 提供轻量级**命令行工具（CLI，无 GUI 依赖）**，实现虚拟串口对的动态创建、列举与销毁。

---

## 二、开发与编译环境说明

### 2.1 工具链版本依赖
* **IDE**：Visual Studio 2022 Community (v143 工具集，需安装带 Spectre 缓解措施的 MSVC 生成工具)
* **Windows SDK**：`10.0.26100.0` (Windows 11 24H2)
* **Windows Driver Kit (WDK)**：`10.0.26100.0`

### 2.2 编译注意事项（关键避坑）
* **必须使用 64 位 MSBuild**：
  因为新版 WDK 26100 仅提供 64 位工具链（不再提供 32 位 `x86\InfVerif.dll`），若使用 32 位 MSBuild 会在最后的 `InfVerif` 校验阶段报错。
* **命令行编译指令**：
  ```cmd
  "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\amd64\MSBuild.exe" VirtualSerial.sln /p:Configuration=Release /p:Platform=x64
  ```
* **测试签名说明**：
  编译成功后，系统会自动在产物目录生成测试证书（`.cer`）并对驱动 `.dll` 及编录文件（`.cat`）进行测试签名。

---

## 三、系统架构设计与数据流向

### 3.1 总体架构拓扑

```mermaid
flowchart LR
    subgraph ClientA["上位机应用 A (如 串口调试助手)"]
        AppA_W["WriteFile(COM10)"]
        AppA_R["ReadFile(COM10)"]
    end

    subgraph ClientB["上位机应用 B (如 嵌入式模拟器)"]
        AppB_W["WriteFile(COM11)"]
        AppB_R["ReadFile(COM11)"]
    end

    subgraph UMDFDriver["UMDF 2.0 虚拟串口驱动栈 (WUDFHost)"]
        subgraph DevA["端口设备 A (COM10)"]
            CtxA["DeviceContext A"]
            ReadQueueA["挂起的读请求队列 (ReadQueue)"]
        end

        subgraph PairCore["成对通道核心 (PAIR_CHANNEL)"]
            Buf_AtoB[("RingBuffer: A -> B")]
            Buf_BtoA[("RingBuffer: B -> A")]
            Lock["自旋锁 / 同步锁"]
            SignalLogic["控制线映射 (RTS/CTS, DTR/DSR)"]
        end

        subgraph DevB["端口设备 B (COM11)"]
            CtxB["DeviceContext B"]
            ReadQueueB["挂起的读请求队列 (ReadQueue)"]
        end
    end

    AppA_W -->|"1. 写入字节流"| Buf_AtoB
    Buf_AtoB -->|"2. 提取数据并完成读请求"| ReadQueueB
    ReadQueueB --> AppB_R

    AppB_W -->|"1. 写入字节流"| Buf_BtoA
    Buf_BtoA -->|"2. 提取数据并完成读请求"| ReadQueueA
    ReadQueueA --> AppA_R
```

### 3.2 零调制解调器（Null-Modem）控制线互联逻辑
在标准串口通信中，控制线交叉映射规则如下：
* **RTS (Request To Send)** $\rightarrow$ 对端 **CTS (Clear To Send)**
* **DTR (Data Terminal Ready)** $\rightarrow$ 对端 **DSR (Data Set Ready)** 与 **DCD (Data Carrier Detect)**
* 当一端调用 `IOCTL_SERIAL_SET_MODEM_CONTROL` 更改电平状态时，驱动计算对端状态，并唤醒对端正在等待 `IOCTL_SERIAL_WAIT_ON_MASK`（如 `SERIAL_EV_CTS`、`SERIAL_EV_DSR`）的 I/O 请求。

---

## 四、驱动层改造详细设计（C 语言）

### 4.1 核心数据结构定义

```c
// 定义配对通道结构体
typedef struct _SERIAL_PAIR_CHANNEL {
    WDFSPINLOCK         Lock;
    ULONG               PairId;
    
    // A -> B 通道
    RING_BUFFER         BufferAtoB;
    // B -> A 通道
    RING_BUFFER         BufferBtoA;
    
    // 设备上下文引用
    struct _DEVICE_CONTEXT *DeviceA;
    struct _DEVICE_CONTEXT *DeviceB;
    
    // 双方控制线状态寄存器
    ULONG               ModemControlA;
    ULONG               ModemControlB;
} SERIAL_PAIR_CHANNEL, *PSERIAL_PAIR_CHANNEL;

// 设备上下文扩展 (device.h)
typedef struct _DEVICE_CONTEXT {
    WDFDEVICE               Device;
    ULONG                   PairId;         // 所属配对组 ID
    ULONG                   PairRole;       // 角色: 0=A端, 1=B端
    PSERIAL_PAIR_CHANNEL    PairChannel;    // 指向所属的配对通道
    WDFQUEUE                ReadQueue;      // 挂起的未决读请求队列
    WDFQUEUE                WaitMaskQueue;  // 挂起的等待串口事件请求队列
    ULONG                   WaitMask;       // 监听的事件掩码 (SERIAL_EV_RXCHAR 等)
    // ... 其他串口参数 (BaudRate, LineControl 等)
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;
```

### 4.2 全局配对管理器（Pair Manager）
维护一个通道列表（支持动态根据 `PairId` 匹配）：
```c
// 伪代码：全局管理函数
PSERIAL_PAIR_CHANNEL PairManager_GetOrCreateChannel(ULONG PairId);
VOID PairManager_RegisterDevice(PDEVICE_CONTEXT Context);
VOID PairManager_UnregisterDevice(PDEVICE_CONTEXT Context);
```
当设备在 `EvtDeviceAdd` 初始化时：
1. 读取注册表（`Device Parameters` 下的 `PairId` 和 `PairRole`）。
2. 从配对管理器获取或创建通道对象，将自身注册为该通道的 `DeviceA` 或 `DeviceB`。

### 4.3 读写逻辑改造 (`queue.c`)

#### 写入流程 (`EvtIoWrite`)
当应用向 `Device A` 写入数据时：
1. 获取对端设备指针 `Device B`。
2. 获取配对锁，将写入数据拷贝到 `BufferAtoB`。
3. 检查 `Device B` 的 `ReadQueue` 是否有挂起的读请求：
   * 若有挂起读请求，调用 `WdfIoQueueRetrieveNextRequest` 取出请求。
   * 从 `BufferAtoB` 中读取数据填充到该请求的输出缓冲区。
   * 调用 `WdfRequestCompleteWithInformation` 完成对端的读请求。
4. 完成当前 `Device A` 的写请求（`WdfRequestCompleteWithInformation`）。
5. 若 `Device B` 监听了 `SERIAL_EV_RXCHAR` 事件，唤醒其 `WaitMaskQueue` 中等待的请求。

#### 读取流程 (`EvtIoRead`)
当应用向 `Device B` 读取数据时：
1. 获取配对锁，检查来源缓冲区 `BufferAtoB` 是否有数据：
   * **有数据**：直接从 `BufferAtoB` 拷贝到当前请求的内存缓冲区，调用 `WdfRequestCompleteWithInformation` 完成请求。
   * **无数据**：将当前请求转发到自身的 `ReadQueue` 中挂起（`WdfRequestForwardToIoQueue`），等待对端写入时唤醒。

### 4.4 端口命名与符号链接 (`device.c`)
在 `EvtDeviceAdd` 中：
1. 读取注册表中的 `PortName`（如 `COM10`）。
2. 调用 `WdfDeviceCreateSymbolicLink(Device, &symbolicLinkName)`，创建类似于 `\DosDevices\COM10` 的符号链接。
3. 在系统注册表 `HKEY_LOCAL_MACHINE\HARDWARE\DEVICEMAP\SERIALCOMM` 写入该端口键值，使所有通用串口调试工具能自动识别。

---

## 五、命令行管理工具 (CLI) 设计

该工具无需图形界面，支持独立编译成单文件控制台程序（如 `vserial.exe`），通过 Windows 原生 **SetupAPI** 与 **CfgMgr32** 动态操作驱动设备节点。

### 5.1 CLI 命令规范
```bash
# 1. 创建成对虚拟串口 (指定 Pair ID 与 端口名)
vserial pair add --id 1 --portA COM10 --portB COM11

# 2. 列出当前已安装的所有虚拟串口对
vserial pair list

# 3. 删除指定配对 (通过 Pair ID)
vserial pair remove --id 1

# 4. 驱动安装与证书信任 (首次配置)
vserial driver install
```

### 5.2 核心实现流程（C/C++ 原生 API）

```cpp
// 核心逻辑简述
#include <windows.h>
#include <setupapi.h>
#include <cfgmgr32.h>
#include <devguid.h>

// 1. 创建单个设备节点并配置参数
bool CreatePortNode(const wchar_t* hwId, const wchar_t* portName, DWORD pairId, DWORD role) {
    HDEVINFO devInfo = SetupDiCreateDeviceInfoList(&GUID_DEVCLASS_PORTS, NULL);
    SP_DEVINFO_DATA devData = { sizeof(SP_DEVINFO_DATA) };
    
    // 注册设备
    SetupDiCreateDeviceInfo(devInfo, L"Ports", &GUID_DEVCLASS_PORTS, NULL, NULL, DICD_GENERATE_ID, &devData);
    SetupDiSetDeviceRegistryProperty(devInfo, &devData, SPDRP_HARDWAREID, (PBYTE)hwId, (wcslen(hwId) + 2) * sizeof(wchar_t));
    SetupDiCallClassInstaller(DIF_REGISTERDEVICE, devInfo, &devData);

    // 写入 Device Parameters (供驱动 EvtDeviceAdd 读取)
    HKEY hKey = SetupDiCreateDevRegKey(devInfo, &devData, DICS_FLAG_GLOBAL, 0, DIREG_DEV, NULL, NULL);
    RegSetValueExW(hKey, L"PortName", 0, REG_SZ, (PBYTE)portName, (wcslen(portName) + 1) * sizeof(wchar_t));
    RegSetValueExW(hKey, L"PairId", 0, REG_DWORD, (PBYTE)&pairId, sizeof(DWORD));
    RegSetValueExW(hKey, L"PairRole", 0, REG_DWORD, (PBYTE)&role, sizeof(DWORD));
    RegCloseKey(hKey);

    // 安装设备驱动
    SetupDiCallClassInstaller(DIF_INSTALLDEVICE, devInfo, &devData);
    SetupDiDestroyDeviceInfoList(devInfo);
    return true;
}

// 2. 成对创建
void AddPair(DWORD pairId, const wchar_t* portA, const wchar_t* portB) {
    CreatePortNode(L"Root\\VirtualSerial2", portA, pairId, 0); // Role 0 = A端
    CreatePortNode(L"Root\\VirtualSerial2", portB, pairId, 1); // Role 1 = B端
}
```

---

## 六、分阶段实施里程碑规划

| 阶段 | 任务目标 | 核心产出物 |
| :--- | :--- | :--- |
| **阶段 1：数据通道改造** | 改造 `VirtualSerial2`，实现单驱动内双设备互通（静态 INF 预配置 2 个设备节点测试）。 | 能用串口助手在两个预设 COM 口间正常收发文本与二进制数据。 |
| **阶段 2：控制信号联锁** | 实现 RTS/CTS、DTR/DSR 状态映射以及 `SERIAL_EV_` 事件掩码通知。 | 支持硬件流控、波特率设置、超时配置等串口属性。 |
| **阶段 3：CLI 工具开发** | 编写控制台程序 `vserial.exe`，实现动态增删查。 | 可通过命令行动态增删 `COMx` 对，无需重启系统。 |
| **阶段 4：自动化部署打包** | 编写安装脚本与测试用例（如 Python `pyserial` 自动化回环测试脚本）。 | 交付开箱即用的完整发行包。 |
