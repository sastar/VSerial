# VSerial: 基于 UMDF 2.0 的成对虚拟串口系统 (类似 com0com)

本项目基于微软官方驱动示例 `VirtualSerial2` 进行重构，实现了类似 **com0com** 的成对虚拟串口（Virtual COM Port Pair）驱动系统，并提供命令行管理工具（`vserial.exe`）与现代化 WPF 图形管理工具（`vserial-gui.exe`），可动态添加、删除、查询虚拟串口对及管理驱动程序生命周期。

---

## 一、核心特性

1. **成对虚拟串口 (Virtual COM Port Pair)**：
   * 端口成对创建（例如 `COM10` $\leftrightarrow$ `COM11`）。
   * 零调制解调器（Null-Modem）互通：向一端写入数据，另一端即时读取。
   * 控制线硬件流控联锁映射（RTS $\leftrightarrow$ CTS，DTR $\leftrightarrow$ DSR/DCD）。
   * 支持标准异步事件监听（`WaitCommEvent`，如 `SERIAL_EV_RXCHAR`、`SERIAL_EV_CTS`、`SERIAL_EV_BREAK` 等）及读写超时语义。
2. **纯内存高速通信**：
   * 双向 128KB 环形通道缓冲（满足高波特率及大文件稳定传输）。
3. **命令行管理程序 (`vserial.exe`)**：
   * 无图形界面依赖，独立控制台程序。
   * 支持 Windows SetupAPI / CfgMgr32 动态增删设备节点，无需重启计算机。
   * 表格化列出当前所有虚拟串口对及驱动运行状态。
4. **WPF 图形管理程序 (`vserial-gui.exe`)**：
   * 现代化无边框圆角界面，支持 **简体中文 / English** 双语热切换（自动同步安装语言偏好）。
   * 内置管理员权限检测与一键提权重启提示。
   * 提供新建串口对向导（自动推荐可用 `Pair ID` 与端口号，前端实时校验 `Pair ID` 与端口冲突）。
   * 支持表格行内一键删除、选中项删除、批量清空及一键安装/修复/卸载驱动。

---

## 二、编译与构建

### 2.1 工具链要求
* **Visual Studio 2022**（v143 工具集，需安装带 Spectre 缓解措施的 MSVC 生成工具）
* **Windows SDK & WDK**：`10.0.26100.0`（Windows 11 24H2）

### 2.2 一键自动化发布与安装包打包
在 PowerShell (pwsh) 中执行统一发布脚本：
```powershell
# 默认仅编译驱动、发布 CLI / WPF GUI（零 pdb 符号），并生成 Inno Setup 安装包
pwsh -File .\scripts\build_release.ps1

# 同时生成安装包与绿色便携版压缩包
pwsh -File .\scripts\build_release.ps1 -BuildPortable

# 跳过安装包，仅编译并打包免安装便携版
pwsh -File .\scripts\build_release.ps1 -SkipInstaller
```

### 2.3 生成产物 (`dist/`)
* **安装包**：`dist/VSerial-Setup-v2.0.1-x64.exe`（现代化 Windows 安装向导，集成驱动预安装与 PATH 环境自动配置）
* **绿色便携版**：`dist/VSerial-v2.0.1-Portable-x64.zip`（解压即用的免安装包）

---

## 三、命令行管理程序使用指南

> **提示**：管理硬件设备需要**以管理员身份运行终端**。

### 1. 驱动生命周期管理
```bash
# 查看驱动在 Windows DriverStore 中的真实安装状态与当前活动端口对
vserial.exe status
# 等价命令
vserial.exe driver status

# 预安装驱动包与测试签名证书至 Windows DriverStore（可加 --inf 指定路径）
vserial.exe driver install

# 级联清理所有虚拟串口设备并从 DriverStore 彻底卸载驱动
vserial.exe driver uninstall
```

### 2. 创建虚拟串口对
```bash
# 标准命令（指定 Pair ID 与端口名）
vserial.exe pair add --id 1 --portA COM10 --portB COM11

# 快捷命令（自动分配可用 Pair ID）
vserial.exe create COM10 COM11

# 快捷命令（显式指定 Pair ID）
vserial.exe create 1 COM10 COM11
```

### 3. 列出当前已安装的虚拟串口对
```bash
vserial.exe pair list
# 或使用快捷命令
vserial.exe list
```
输出示例：
```
=========================================================
  VSerial CLI - Virtual COM Port Manager
  Powered by Windows UMDF 2.0 Virtual Serial Driver
=========================================================

Pair ID   Port A         Port B         Status
----------------------------------------------------------------------
1         COM10          COM11          Normal
----------------------------------------------------------------------
```

### 4. 删除虚拟串口对
```bash
# 根据 Pair ID 删除指定串口对
vserial.exe pair remove --id 1
# 或使用快捷命令
vserial.exe delete 1

# 清空所有已安装的虚拟串口对
vserial.exe pair remove --all
# 或使用快捷命令
vserial.exe delete all
```

### 5. 图形界面管理程序 (`vserial-gui.exe`)
直接双击运行 `vserial-gui.exe`（修改设备或驱动时可通过顶部提示一键“以管理员身份重启”）：
* 在主界面可实时查看每对虚拟串口的运行状态及底层驱动在 DriverStore 中的真实状态；
* 点击【新建虚拟串口对】即可使用带自动推荐与实时冲突校验的向导对话框；
* 支持直接点击行内【删除】按钮、选中后点击【删除选中项】或【清空全部】；
* 支持右上角下拉框热切换简体中文 / English 界面语言。

---

## 四、自动化测试

项目提供了配套的 Python 自动化测试脚本 [tests/test_serial_pair.py](file:///e:/ProgramCode/VSerial/tests/test_serial_pair.py)：
```bash
# 安装依赖
pip install pyserial

# 执行互通与流控测试
python tests/test_serial_pair.py --portA COM10 --portB COM11
```
测试内容包括：
1. 文本数据双向全双工收发；
2. 64KB 随机二进制数据传输及 MD5 完整性校验；
3. RTS/CTS 与 DTR/DSR 硬件流控线联锁映射验证。
