<div align="center">

<img src="docs/vserial.png" alt="VSerial Logo" width="128" height="128" />

# VSerial

基于 UMDF 2.0 的 Windows 10/11 成对虚拟串口系统。

[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6.svg?logo=windows)](https://microsoft.com/windows)
[![Driver](https://img.shields.io/badge/driver-UMDF%202.0-blue.svg)](https://learn.microsoft.com/zh-cn/windows-hardware/drivers/wdf/overview-of-the-umdf)
[![Framework](https://img.shields.io/badge/.NET-8.0-512BD4.svg?logo=dotnet)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![Release](https://img.shields.io/badge/release-v2.3.1-orange.svg)](https://github.com/sastar/VSerial/releases)

[English](README.md) | [简体中文](README_zh.md)

</div>

---

## 概述

VSerial 能够在 Windows 系统中创建成对互通的虚拟串口（例如 `COM10` 与 `COM11`）。写入一端端口的数据可即时从另一端读取，并完整支持硬件流控信号（RTS/CTS、DTR/DSR/DCD）的联锁映射。

项目包含：
- **桌面图形界面** (`vserial-gui.exe`)：用于查看和管理虚拟串口对的 WPF 应用程序。
- **命令行工具** (`vserial.exe`)：用于脚本调用和无头环境管理的控制台程序。
- **UMDF 2.0 驱动**：运行于用户态空间的 Windows 驱动程序，隔离于系统内核之外。

---

## 背景

长期以来，[com0com](https://sourceforge.net/projects/com0com/) 是 Windows 下测试串口通信的经典工具。但在现代 Windows 10 和 11 系统上使用时，存在一些实际问题：

1. **内核驱动稳定性**：com0com 基于早期的 KMDF 0.9 内核态驱动（Ring 0）。一旦出现并发冲突或异常缓冲区状态，极易导致系统蓝屏崩溃（BSOD）。
2. **驱动签名限制**：其老旧签名与 UEFI 安全启动及现代 Windows 驱动策略常发生冲突，导致安装失败。
3. **缓冲区较小**：默认 1 KB 的内部缓冲区在高波特率持续传输或突发数据包时容易发生溢出丢包。
4. **项目停更**：上游项目已长期停止维护。

VSerial 针对这些问题进行了重新设计：底层改用微软推荐的 **UMDF 2.0（用户模式驱动程序框架）**，驱动逻辑运行在用户态驱动宿主进程（`WUDFHost.exe`）中，驱动异常不会波及 Windows 内核。内部双向内存环形缓冲扩充至 **128 KB**，并通过 Windows SetupAPI 与 CfgMgr32 实现免重启的设备动态即插即用。

---

## 特性

- **纯内存零调制解调器仿真**：成对端口间通过内存环形缓冲直接传输，支持标准异步串口事件（`WaitCommEvent`）、读写超时、完整 `BREAK` 信号（发送暂停/恢复、`EV_BREAK` 与读后清零的 `CE_BREAK`）与立即字符发送。
- **串口独占访问保护**：通过 `EvtDeviceFileCreate` 原子控制防止多个进程同时打开同一个 COM 端口（返回 `ERROR_ACCESS_DENIED`）。
- **硬件与软件流控**：完整映射控制信号线（RTS $\leftrightarrow$ CTS，DTR $\leftrightarrow$ DSR/DCD），支持 `CTS`/`DSR`/`DCD` 硬件流控阻塞、基于水位的 `RTS`/`DTR` 自动流控以及 `XON`/`XOFF` 软件流控。
- **128 KB 环形缓冲与写背压队列**：双向各 128 KB 内存缓冲，配合 FIFO 挂起写队列与写超时机制，突发大吞吐下避免静默丢包。
- **用户态驱动隔离**：基于 UMDF 2.0 运行于用户态，杜绝内核蓝屏风险。
- **动态设备管理**：通过 SetupAPI 和 CfgMgr32 在运行时增删端口，支持真实 Windows DriverStore 安装状态检测，无需重启系统。
- **双端管理支持**：提供现代化 WPF 桌面端（支持中英双语热切换、实时监控面板、启/禁用控制、JSON 配置导入导出、行内快捷删除与 Pair ID / 端口冲突实时校验）与独立命令行工具。
- **无侵入实时监控与波特率限速**：内置只读监控通道（`\\.\COMx\monitor`），在不影响独占打开的前提下实时展示打开状态、帧格式、RX/TX 字节数与速率、`RTS`/`CTS`/`DTR`/`DSR`/`DCD`/`BRK` 指示灯及阻塞原因；支持可选严格波特率仿真限速（10 bit/字节令牌桶），适配 Modbus RTU 等对帧间隔敏感的协议。
- **多拓扑虚拟路由引擎**：UMDF 2.0 驱动通用路由层支持 `Pair`（`1↔1`）、`Loopback`（单端口自环）、`Split`（`1→N` 分流广播）、`Join`（`N→1` 多路汇聚）和 `Bundle`（`N↔N` 全互联总线），单通道最高支持 16 个成员端口。
- **物理硬件串口桥接**：内置用户态异步桥接引擎（`HardwarePortBridgeService`），支持 `Split` 将 1 个物理串口共享给多个上位机软件，以及 `Join` 将多个物理串口汇聚至 1 个虚拟串口，并自动同步波特率与帧格式。

---

## 界面展示

### 桌面端管理台
![VSerial GUI](docs/pic1.png)

### 命令行工具
![VSerial CLI](docs/pic2.png)

---

## 安装说明

从 [Releases](https://github.com/sastar/VSerial/releases) 页面下载发布产物：

- **安装程序** (`VSerial-Setup-v2.3.1-x64.exe`)：自动预安装驱动、桌面端并配置系统环境变量 `PATH`。
- **绿色便携版** (`VSerial-v2.3.1-Portable-x64.zip`)：解压即用的免安装独立包（需已安装 .NET 8.0 Desktop Runtime）。

---

## 命令行使用

> 提示：管理系统硬件设备需要以管理员身份运行终端。

### 驱动状态与生命周期管理
```cmd
vserial.exe status
vserial.exe driver status
vserial.exe driver install
vserial.exe driver uninstall
```

### 创建虚拟串口对
```cmd
# 标准命令（可附加 --emulate-baud 开启严格波特率限速）
vserial.exe pair add --id 1 --portA COM10 --portB COM11
vserial.exe pair add --id 2 --portA COM12 --portB COM13 --emulate-baud

# 启用 / 禁用已有串口对（无需删除重建）
vserial.exe pair enable --id 1
vserial.exe pair disable --id 1

# 快捷命令（自动分配 Pair ID）
vserial.exe create COM10 COM11

# 快捷命令（显式指定 Pair ID）
vserial.exe create 1 COM10 COM11
```

### 查看已安装的串口对
```cmd
vserial.exe pair list
# 快捷命令
vserial.exe list
```

### 删除虚拟串口对
```cmd
vserial.exe pair remove --id 1
vserial.exe delete 1

# 清空所有串口对
vserial.exe pair remove --all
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
# 实时刷新端口打开状态、速率与控制线电平（500ms）
vserial.exe monitor COM10

# 导出 / 导入虚拟串口对配置方案（JSON）
vserial.exe export pairs.json
vserial.exe import pairs.json
```

---

## 自动化测试

### .NET 单元测试
运行 `VSerial.Core`（94 项）与 `VSerial.UI` ViewModel（36 项）单元测试：

```powershell
dotnet test tests\VSerial.Core.Tests\VSerial.Core.Tests.csproj
dotnet test tests\VSerial.UI.Tests\VSerial.UI.Tests.csproj
```

### Python 端到端串口测试
项目在 `tests/test_serial_pair.py` 中提供了基于 Python 的端到端测试脚本：

```bash
pip install pyserial
python tests/test_serial_pair.py --portA COM10 --portB COM11
```

测试包含以下内容：
- 双向全双工文本数据回环收发
- 32 KB 突发缓冲暂存及 1 MB 单向 / 2 MB 双向全双工流式传输 MD5 校验
- RTS/CTS 与 DTR/DSR 控制线状态切换验证
- 硬件（RTS/CTS）与软件（XON/XOFF）流控阻塞与恢复验证
- 256 KB 超缓冲写背压零丢包、双端 `rtscts` 自动就绪及 `BREAK` 暂停 / `CE_BREAK` 上报验证
- `\\.\COMx\monitor` 无侵入并发监控查询及 9600 bps 严格波特率限速耗时校验

GUI/Qt 兼容性与串口独占保护可通过以下命令验证：
```bash
python tests/test_gui_compatibility.py COM10
```

吞吐量与往返延迟基准压测可通过以下命令运行：
```bash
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
# 默认构建：编译驱动、发布 CLI/GUI 并生成 Inno Setup 安装包
pwsh -File .\scripts\build_release.ps1

# 按需额外生成免安装绿色便携包 (.zip)：
pwsh -File .\scripts\build_release.ps1 -BuildPortable

# 跳过安装包，仅生成绿色便携包 (.zip)：
pwsh -File .\scripts\build_release.ps1 -SkipInstaller

# 自定义覆盖版本号（默认读取根目录 Directory.Build.props）：
pwsh -File .\scripts\build_release.ps1 -Version 2.1.0
```

生成的输出文件位于 `dist/` 目录。

---

## 开源协议

[MIT](LICENSE)
