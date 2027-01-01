<div align="center">

<img src="docs/vserial.png" alt="VSerial Logo" width="128" height="128" />

# VSerial

A modern, crash-resistant virtual COM port & physical serial bridging suite for Windows 10 and 11, built on **UMDF 2.0**, **.NET 8**, and **WPF-UI**.

[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6.svg?logo=windows)](https://microsoft.com/windows)
[![Driver](https://img.shields.io/badge/driver-UMDF%202.0-blue.svg)](https://learn.microsoft.com/en-us/windows-hardware/drivers/wdf/overview-of-the-umdf)
[![Framework](https://img.shields.io/badge/.NET-8.0-512BD4.svg?logo=dotnet)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![Release](https://img.shields.io/badge/release-v2.3.1-orange.svg)](https://github.com/sastar/VSerial/releases)

[English](README.md) | [简体中文](README_zh.md)

</div>

---

## Overview

**VSerial** is an open-source virtual serial port suite for modern Windows 10/11 systems. Beyond classic Null-Modem pairs (`COM10 ↔ COM11`), it provides multi-topology routing (`Pair`, `Loopback`, `Split`, `Join`, `Bundle`), physical hardware COM port bridging backed by a standalone Windows service, and non-intrusive live monitoring.

It ships as four tightly integrated components:

- **Desktop GUI (`vserial-gui.exe`)**: Modern Fluent Design (WPF-UI 4.3) management console with visual topologies, live RX/TX metrics, creation wizard, and English/Chinese hot-switching.
- **Background Bridge Service (`vserial-bridge.exe`)**: Optional .NET 8 Windows Service (`VSerialBridge`) that keeps physical `Split`/`Join` bridges running even after closing the GUI, with auto-reconnect for USB hot-plugging.
- **CLI Tool (`vserial.exe`)**: Scriptable console utility for automation, CI, and headless environments.
- **UMDF 2.0 Driver (`VirtualSerial2um`)**: User-mode virtual serial port driver isolated from the Windows kernel.

---

## Screenshots

### Modern Management Console (Physical Join Topology & Live Metrics)

![VSerial Main GUI](docs/screenshot-main.jpg)

### Visual Multi-Topology Creation Wizard (Split 1→N with Physical Port Binding)

![VSerial Create Wizard](docs/screenshot-wizard.png)

### Command-Line Interface

![VSerial CLI](docs/cmdline.png)

---

## Why VSerial?

For years, [com0com](https://sourceforge.net/projects/com0com/) was the go-to utility for virtual COM ports on Windows. On modern Windows 10 and 11, however, it comes with practical limitations:

| Aspect                  | Legacy com0com                         | VSerial (UMDF 2.0)                                                     |
| ----------------------- | -------------------------------------- | ---------------------------------------------------------------------- |
| **Driver Model**        | Legacy KMDF 0.9 (Kernel Mode / Ring 0) | **UMDF 2.0** (User Mode / `WUDFHost.exe`, zero BSOD risk)              |
| **Buffer Size**         | 1 KB default (prone to overflow)       | **128 KB per direction** + FIFO write backpressure queue               |
| **Topologies**          | Pair only (`1↔1`)                      | **Pair / Loopback / Split / Join / Bundle** (up to 16 ports/channel)   |
| **Physical Bridging**   | Requires separate external tools       | **Built-in async bridge + `VSerialBridge` background service**         |
| **Monitoring & Pacing** | None                                   | **Non-intrusive `\\.\COMx\monitor` + optional strict baudrate pacing** |
| **UI & Automation**     | WinForms utility / setupc              | **WPF-UI 4.3 Fluent GUI (light/dark, bilingual) + modern CLI**         |

---

## Supported Topologies

| Topology     | Direction | Physical COM Support              | Typical Use Case                                                      |
| ------------ |:---------:|:---------------------------------:| --------------------------------------------------------------------- |
| **Pair**     | `1 ↔ 1`   | Pure virtual                      | Classic Null-Modem link between two apps (e.g., simulator ↔ debugger) |
| **Loopback** | `1 ↺ 1`   | Pure virtual                      | Self-echo testing for a single serial application                     |
| **Split**    | `1 → N`   | **1 physical** or virtual source  | Share one GPS/sensor/PLC COM port across multiple apps simultaneously |
| **Join**     | `N → 1`   | **N physical** or virtual sources | Aggregate multiple hardware COM streams into one virtual port         |
| **Bundle**   | `N ↔ N`   | Pure virtual                      | Shared multi-port bus where every member broadcasts to all peers      |

---

## Core Features

### Driver & Serial Protocol Emulation

- **UMDF 2.0 User-Mode Isolation**: Executes inside `WUDFHost.exe` so driver faults cannot crash the Windows kernel.
- **Full Flow Control & Signal Mapping**: Interlocked Null-Modem lines (`RTS ↔ CTS`, `DTR ↔ DSR/DCD`), blocking handshake gating (`CTS`/`DSR`/`DCD`, watermark-driven auto-RTS/auto-DTR), and `XON`/`XOFF` software flow control.
- **128 KB Ring Buffer & Zero-Loss Backpressure**: Large bi-directional buffers paired with FIFO pending write queues and read/write timeouts (verified with 256 KB burst & 1 MB / 2 MB full-duplex MD5 streaming).
- **BREAK & Exclusive Access**: Accurate `BREAK` transmit pause/resume (`EV_BREAK` and clear-on-read `CE_BREAK`) plus atomic Win32 exclusive open protection (`ERROR_ACCESS_DENIED`).
- **Lock-Free Atomic Counters**: `Interlocked*64` traffic statistics keep `IOCTL_SERIAL_GET_STATS` / `CLEAR_STATS` completely lock-free.

### Physical Bridging & Background Service

- **`VSerialBridge` Windows Service**: Keeps `Split` and `Join` physical COM bridges running in the background after closing the GUI, with exponential backoff auto-reconnect (`1s → 2s → 3s`) for USB-to-serial hot-plugging.
- **Named Pipe IPC with Seamless Fallback**: Communicates over `\\.\pipe\VSerialBridgeControl` with proper `PipeSecurity` ACLs. The portable package automatically falls back to in-process bridging when the service is not installed.
- **Hidden Internal Bridge Nodes**: Internal bridge endpoints use `BridgePortName` (`VSERIAL_BR_*`), skip `GUID_DEVINTERFACE_COMPORT` and `SERIALCOMM`, hide in Device Manager UI, and clean up `MsPorts.dll`-assigned ghost `PortName` values.
- **Readable Friendly Names**: Writes descriptive `SPDRP_FRIENDLYNAME` and `SPDRP_DEVICEDESC` (e.g., `VSerial Join [COM8+COM9]`) visible in Device Manager as well as Qt / VOFA+ serial dropdowns.

### Modern Desktop UI & Operations

- **Fluent Design (WPF-UI 4.3)**: Compact horizontal `NavigationView`, light/dark theme toggle, live English/Chinese hot-switching, crisp high-DPI `FluentWindow` creation wizard, centered topology diagrams, and real-time determinate creation progress bar.
- **Non-Intrusive Live Monitoring (`\\.\COMx\monitor`)**: Displays open state, frame format (e.g., `115200 8N1`), RX/TX totals & live rates, queue depth, pending TX count, `RTS`/`CTS`/`DTR`/`DSR`/`DCD`/`BRK` indicators, and hold reasons without interfering with exclusive handles.
- **Strict Baudrate Pacing**: Optional 10 bits/byte token-bucket pacing to emulate real line timing for protocols like Modbus RTU.
- **Fast Creation & Self-Healing Cleanup**: Skips redundant full-driver `INSTALLFLAG_FORCE` updates when per-node `DiInstallDevice` succeeds, filters already-occupied physical COM ports from dropdowns, supports JSON profile export/import, and automatically cleans orphaned `DEVICEMAP\SERIALCOMM` entries on delete/clear.

---

## Installation

Download the latest release from [GitHub Releases](https://github.com/sastar/VSerial/releases):

- **Installer (`VSerial-Setup-v2.3.1-x64.exe`)** *(Recommended)*: Installs the UMDF 2.0 driver, desktop GUI, CLI (adds to `PATH`), and includes a default-checked option to install and start the **`VSerialBridge`** background service.
- **Portable (`VSerial-v2.3.1-Portable-x64.zip`)**: Extract-and-run package (requires .NET 8.0 Desktop Runtime). Smoothly falls back to in-process bridging when `VSerialBridge` is not installed.

---

## CLI Usage

> Note: Device and driver management requires an elevated terminal (Run as Administrator).

### Driver status & lifecycle

```cmd
vserial.exe status
vserial.exe driver status
vserial.exe driver install
vserial.exe driver uninstall
```

### Manage port pairs

```cmd
# Create a pair (append --emulate-baud for strict baudrate pacing)
vserial.exe pair add --id 1 --portA COM10 --portB COM11
vserial.exe pair add --id 2 --portA COM12 --portB COM13 --emulate-baud

# Enable / disable without deleting
vserial.exe pair enable --id 1
vserial.exe pair disable --id 1

# Shortcuts
vserial.exe create COM10 COM11
vserial.exe create 1 COM10 COM11
vserial.exe list
vserial.exe delete 1
vserial.exe delete all
```

### Multi-topology channels & physical bridging

```cmd
# Self-loopback port
vserial.exe loopback COM30

# 1->N Split broadcast (--physical shares a real hardware COM port)
vserial.exe split COM40 COM41 COM42
vserial.exe split COM3 COM10 COM11 --physical

# N->1 Join aggregation (--physical aggregates multiple hardware COM ports)
vserial.exe join COM50 COM51 --to COM52
vserial.exe join COM3 COM4 --to COM10 --physical

# N<->N Shared bus
vserial.exe bundle COM60 COM61 COM62

# Run foreground bridge daemon for a hardware-backed channel
vserial.exe bridge --id 2
```

### Live monitor & profile backup

```cmd
# Non-intrusive live metrics monitor (500 ms refresh)
vserial.exe monitor COM10

# Export / import channel configuration (JSON)
vserial.exe export pairs.json
vserial.exe import pairs.json
```

---

## Testing & Benchmarking

### .NET Unit Tests

Run unit tests for `VSerial.Core` (94 tests) and `VSerial.UI` ViewModels (36 tests):

```powershell
dotnet test tests\VSerial.Core.Tests\VSerial.Core.Tests.csproj
dotnet test tests\VSerial.UI.Tests\VSerial.UI.Tests.csproj
```

### Python End-to-End Serial Tests

```bash
pip install pyserial
python tests/test_serial_pair.py --portA COM10 --portB COM11
```

Covers full-duplex text transmission, 32 KB burst and 1 MB / 2 MB streaming MD5 checks, RTS/CTS & DTR/DSR mapping, hardware & XON/XOFF blocking/recovery, 256 KB write backpressure, dual-port `rtscts` auto-readiness, `BREAK` pause / `CE_BREAK`, `\\.\COMx\monitor` polling, and 9600 bps strict baudrate pacing.

### Compatibility & Throughput Benchmarks

```bash
# GUI/Qt compatibility and exclusive access check
python tests/test_gui_compatibility.py COM10

# End-to-end throughput (KB/s, MB/s) and round-trip latency (Min/P50/P95/P99/Max)
python tests/benchmark_vserial.py --portA COM10 --portB COM11
```

---

## Building from Source

### Requirements

- **Visual Studio 2022** (v143 toolset with Spectre-mitigated libs)
- **Windows SDK & WDK**: `10.0.26100.0`
- **.NET 8.0 SDK**
- **Inno Setup 6** (optional, for installer build)

### Build Script

```powershell
# Default: build driver, publish CLI/GUI/BridgeService, and create installer
pwsh -NoProfile -File .\scripts\build_release.ps1

# Also build portable zip package:
pwsh -NoProfile -File .\scripts\build_release.ps1 -BuildPortable

# Skip installer and build portable zip only:
pwsh -NoProfile -File .\scripts\build_release.ps1 -SkipInstaller

# Custom version override (defaults to Directory.Build.props):
pwsh -NoProfile -File .\scripts\build_release.ps1 -Version 2.3.1
```

Build artifacts are generated in `dist/`.

---

## License

[MIT](LICENSE)
