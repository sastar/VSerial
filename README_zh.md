<div align="center">

<img src="docs/vserial.png" alt="VSerial Logo" width="128" height="128" />

# VSerial

基于 **UMDF 2.0**、**.NET 8** 与 **WPF-UI** 构建的现代化 Windows 10/11 多拓扑虚拟串口与物理串口桥接套件。

[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6.svg?logo=windows)](https://microsoft.com/windows)
[![Driver](https://img.shields.io/badge/driver-UMDF%202.0-blue.svg)](https://learn.microsoft.com/zh-cn/windows-hardware/drivers/wdf/overview-of-the-umdf)
[![Framework](https://img.shields.io/badge/.NET-8.0-512BD4.svg?logo=dotnet)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![Release](https://img.shields.io/badge/release-v2.3.1-orange.svg)](https://github.com/sastar/VSerial/releases)

[English](README.md) | [简体中文](README_zh.md)

</div>

---

## 概述

**VSerial** 是一款面向现代 Windows 10/11 的开源虚拟串口套件。除了经典的零调制解调器串口对（`COM10 ↔ COM11`），它还原生支持多拓扑路由（`Pair`、`Loopback`、`Split`、`Join`、`Bundle`）、基于独立后台服务的物理硬件串口桥接，以及无侵入实时监控。

项目包含四个紧密协同的组件：

- **桌面管理端（`vserial-gui.exe`）**：基于 WPF-UI 4.3 的 Fluent 现代化管理界面，提供可视化拓扑、实时收发监控、高清新建向导与中英文热切换。
- **后台桥接服务（`vserial-bridge.exe`）**：可选的 .NET 8 Windows Service（`VSerialBridge`），关闭 GUI 后依然保持物理串口 `Split`/`Join` 桥接持续运行，支持 USB 热拔插自动重连。
- **命令行工具（`vserial.exe`）**：便于脚本编排、自动化测试与无界面环境管理的控制台程序。
- **UMDF 2.0 驱动（`VirtualSerial2um`）**：运行在用户态空间的虚拟串口驱动，与 Windows 内核彻底隔离。

---

## 界面展示

### 现代化主管理台（物理 Join 多路汇聚与实时指标）

![VSerial 主管理台](docs/screenshot-main.jpg)

### 可视化新建通道向导（Split 1→N 分流与物理串口绑定）

![VSerial 新建向导](docs/screenshot-wizard.png)

### 命令行工具

![VSerial CLI](docs/cmdline.png)

---

## 为什么选择 VSerial？

长期以来，[com0com](https://sourceforge.net/projects/com0com/) 是 Windows 下虚拟串口的经典工具，但在现代 Windows 10/11 环境下存在明显局限：

| 对比维度         | 传统 com0com                       | VSerial（UMDF 2.0）                                            |
| ---------------- | ---------------------------------- | -------------------------------------------------------------- |
| **驱动架构**     | 早期 KMDF 0.9 内核态驱动（Ring 0） | **UMDF 2.0** 用户态驱动（`WUDFHost.exe`），杜绝蓝屏            |
| **缓冲容量**     | 默认仅 1 KB（高速突发易丢包）      | **双向各 128 KB** + FIFO 挂起写背压队列                        |
| **拓扑能力**     | 仅支持成对直连（`1↔1`）            | **Pair / Loopback / Split / Join / Bundle**（最多 16 口/通道） |
| **物理串口桥接** | 需额外第三方工具                   | **内置异步桥接引擎 + `VSerialBridge` 后台常驻服务**            |
| **监控与限速**   | 无                                 | **无侵入 `\\.\COMx\monitor` + 可选严格波特率限速**             |
| **界面与自动化** | 传统 WinForms 工具 / setupc        | **WPF-UI 4.3 Fluent 界面（深浅主题、双语）+ 现代 CLI**         |

---

## 支持的拓扑模式

| 拓扑类型     | 数据流向 | 物理串口接入              | 典型应用场景                                        |
| ------------ |:--------:|:-------------------------:| --------------------------------------------------- |
| **Pair**     | `1 ↔ 1`  | 纯虚拟                    | 经典串口对直连（例如设备模拟器 ↔ 上位机调试工具）   |
| **Loopback** | `1 ↺ 1`  | 纯虚拟                    | 单串口自发自收环回测试                              |
| **Split**    | `1 → N`  | **1 个物理源端** 或纯虚拟 | 将 1 个 GPS/传感器/PLC 硬件口同时共享给多个软件读取 |
| **Join**     | `N → 1`  | **N 个物理源端** 或纯虚拟 | 将多个硬件串口数据汇聚至 1 个虚拟串口统一采集       |
| **Bundle**   | `N ↔ N`  | 纯虚拟                    | 多端口共享总线，任一成员发送广播至其余在线成员      |

---

## 核心特性

### 驱动与串口协议仿真

- **UMDF 2.0 用户态隔离**：运行于 `WUDFHost.exe`，驱动异常绝不会触发 Windows 蓝屏（BSOD）。
- **完整流控与信号映射**：支持 `RTS ↔ CTS`、`DTR ↔ DSR/DCD` 联锁映射、`CTS`/`DSR`/`DCD` 硬件流控阻塞、基于水位的自动 `RTS`/`DTR` 控制以及 `XON`/`XOFF` 软件流控。
- **128 KB 环形缓冲与零丢包背压**：双向大缓冲配合 FIFO 写请求队列与读写超时（已通过 256 KB 突发与 1 MB / 2 MB 全双工流式 MD5 校验）。
- **BREAK 信号与独占保护**：完整支持 `BREAK` 发送暂停/恢复（`EV_BREAK` 与读后清零的 `CE_BREAK`），以及符合 Win32 规范的串口独占访问保护（`ERROR_ACCESS_DENIED`）。
- **无锁原子流量统计**：驱动内部计数采用 `Interlocked*64`，`IOCTL_SERIAL_GET_STATS` / `CLEAR_STATS` 完全免锁。

### 物理串口桥接与后台服务

- **`VSerialBridge` 后台常驻服务**：关闭 GUI 窗口后物理串口 `Split`/`Join` 桥接持续运行，支持 USB 转串口热拔插退避自动重连（`1s → 2s → 3s`）。
- **Named Pipe IPC 与便携版平滑降级**：通过 `\\.\pipe\VSerialBridgeControl`（带 `PipeSecurity` ACL）与 GUI/CLI 通信；绿色便携版在未安装服务时自动降级为进程内桥接。
- **隐藏内部桥接节点**：内部桥接端使用 `BridgePortName`（`VSERIAL_BR_*`），跳过 `GUID_DEVINTERFACE_COMPORT` 与 `SERIALCOMM`，在设备管理器中隐藏并自动清除 `MsPorts.dll` 补写的幽灵 `PortName`。
- **可读设备友好名称**：自动写入 `SPDRP_FRIENDLYNAME` 与 `SPDRP_DEVICEDESC`（如 `VSerial Join [COM8+COM9]`），设备管理器与 VOFA+/Qt 串口下拉框均可直观识别。

### 现代桌面端与运维工具

- **Fluent 现代化界面（WPF-UI 4.3）**：紧凑顶部横向 `NavigationView`、深浅主题切换、中英文热切换、高清 `FluentWindow` 创建向导、居中连接拓扑图以及确定性实时创建进度条。
- **无侵入实时监控（`\\.\COMx\monitor`）**：在不影响独占打开的前提下展示打开状态、帧格式（如 `115200 8N1`）、RX/TX 总量与速率、队列水位、挂起写数量、`RTS`/`CTS`/`DTR`/`DSR`/`DCD`/`BRK` 状态灯及阻塞原因。
- **严格波特率仿真限速**：可选 10 bit/字节令牌桶限速，模拟真实串口帧间隔（适配 Modbus RTU 等时序敏感协议）。
- **创建提速与自愈清理**：单节点 `DiInstallDevice` 成功时跳过冗余全量 `INSTALLFLAG_FORCE` 驱动更新；下拉框自动过滤已被占用的物理 COM 口；支持 JSON 配置导入导出；删除/清空时自动清理 `DEVICEMAP\SERIALCOMM` 孤儿 PDO 残留。

---

## 安装说明

从 [GitHub Releases](https://github.com/sastar/VSerial/releases) 下载最新版本：

- **安装程序（`VSerial-Setup-v2.3.1-x64.exe`）** *(推荐)*：自动安装 UMDF 2.0 驱动、桌面 GUI、CLI（配置 `PATH`），并提供默认勾选的 **`VSerialBridge` 后台桥接服务**安装选项。
- **绿色便携版（`VSerial-v2.3.1-Portable-x64.zip`）**：解压即用（需已安装 .NET 8.0 Desktop Runtime），未安装服务时自动降级为进程内桥接。

---

## 命令行使用

> 提示：管理设备与驱动需要以管理员身份运行终端。

### 驱动状态与生命周期管理

```cmd
vserial.exe status
vserial.exe driver status
vserial.exe driver install
vserial.exe driver uninstall
```

### 管理虚拟串口对

```cmd
# 创建串口对（附加 --emulate-baud 开启严格波特率限速）
vserial.exe pair add --id 1 --portA COM10 --portB COM11
vserial.exe pair add --id 2 --portA COM12 --portB COM13 --emulate-baud

# 启用 / 禁用已有串口对（无需删除重建）
vserial.exe pair enable --id 1
vserial.exe pair disable --id 1

# 快捷命令
vserial.exe create COM10 COM11
vserial.exe create 1 COM10 COM11
vserial.exe list
vserial.exe delete 1
vserial.exe delete all
```

### 多拓扑通道与物理串口桥接

```cmd
# 单端口自环
vserial.exe loopback COM30

# 1->N 分流广播（附加 --physical 接入真实物理串口）
vserial.exe split COM40 COM41 COM42
vserial.exe split COM3 COM10 COM11 --physical

# N->1 多路汇聚（附加 --physical 汇聚多个物理串口）
vserial.exe join COM50 COM51 --to COM52
vserial.exe join COM3 COM4 --to COM10 --physical

# N<->N 全互联总线
vserial.exe bundle COM60 COM61 COM62

# 前台运行物理串口桥接守护
vserial.exe bridge --id 2
```

### 实时监控与配置导入导出

```cmd
# 无侵入实时监控端口状态、速率与控制线电平（500ms 刷新）
vserial.exe monitor COM10

# 导出 / 导入通道配置方案（JSON）
vserial.exe export pairs.json
vserial.exe import pairs.json
```

---

## 测试与压测

### .NET 单元测试

运行 `VSerial.Core`（94 项）与 `VSerial.UI` ViewModel（36 项）单元测试：

```powershell
dotnet test tests\VSerial.Core.Tests\VSerial.Core.Tests.csproj
dotnet test tests\VSerial.UI.Tests\VSerial.UI.Tests.csproj
```

### Python 端到端串口测试

```bash
pip install pyserial
python tests/test_serial_pair.py --portA COM10 --portB COM11
```

测试覆盖全双工文本收发、32 KB 突发及 1 MB / 2 MB 流式 MD5 校验、RTS/CTS 与 DTR/DSR 状态映射、硬件/软件流控阻塞与恢复、256 KB 写背压零丢包、双端 `rtscts` 自动就绪、`BREAK` 暂停 / `CE_BREAK` 上报、`\\.\COMx\monitor` 并发监控以及 9600 bps 严格波特率限速校验。

### 兼容性与吞吐延迟压测

```bash
# GUI/Qt 兼容性与串口独占保护验证
python tests/test_gui_compatibility.py COM10

# 端到端吞吐量（KB/s、MB/s）与往返延迟（Min/P50/P95/P99/Max）压测
python tests/benchmark_vserial.py --portA COM10 --portB COM11
```

---

## 从源码编译

### 环境依赖

- **Visual Studio 2022**（v143 工具集，包含带 Spectre 缓解的库）
- **Windows SDK & WDK**：`10.0.26100.0`
- **.NET 8.0 SDK**
- **Inno Setup 6**（可选，用于生成安装包）

### 编译与打包脚本

```powershell
# 默认构建：编译驱动、发布 CLI/GUI/BridgeService 并生成 Inno Setup 安装包
pwsh -NoProfile -File .\scripts\build_release.ps1

# 额外生成免安装绿色便携包 (.zip)：
pwsh -NoProfile -File .\scripts\build_release.ps1 -BuildPortable

# 跳过安装包，仅生成绿色便携包 (.zip)：
pwsh -NoProfile -File .\scripts\build_release.ps1 -SkipInstaller

# 自定义覆盖版本号（默认读取根目录 Directory.Build.props）：
pwsh -NoProfile -File .\scripts\build_release.ps1 -Version 2.3.1
```

生成的输出文件位于 `dist/` 目录。

---

## 开源协议

[MIT](LICENSE)
