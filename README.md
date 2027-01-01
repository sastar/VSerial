<div align="center">

<img src="docs/vserial.png" alt="VSerial Logo" width="128" height="128" />

# VSerial

Virtual COM port pair system for Windows 10 and 11, built on UMDF 2.0.

[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6.svg?logo=windows)](https://microsoft.com/windows)
[![Driver](https://img.shields.io/badge/driver-UMDF%202.0-blue.svg)](https://learn.microsoft.com/en-us/windows-hardware/drivers/wdf/overview-of-the-umdf)
[![Framework](https://img.shields.io/badge/.NET-8.0-512BD4.svg?logo=dotnet)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![Release](https://img.shields.io/badge/release-v2.3.1-orange.svg)](https://github.com/sastar/VSerial/releases)

[English](README.md) | [简体中文](README_zh.md)

</div>

---

## Overview

VSerial creates virtual COM port pairs (e.g. `COM10` <-> `COM11`) on Windows. Data written to one port is immediately available to read from the other, with full hardware flow control signal mapping (RTS/CTS, DTR/DSR/DCD).

It includes:
- **GUI** (`vserial-gui.exe`): A desktop application for viewing and managing port pairs.
- **CLI** (`vserial.exe`): A command-line tool for scripting and automated environments.
- **UMDF 2.0 Driver**: A user-mode driver that runs in user space rather than the Windows kernel.

---

## Background

For years, [com0com](https://sourceforge.net/projects/com0com/) was the standard utility for virtual serial ports on Windows. However, running it on modern Windows 10 and 11 presents practical issues:

1. **Kernel Driver Stability**: com0com runs as a legacy kernel-mode driver (KMDF 0.9 / Ring 0). Unexpected concurrency or buffer states can cause a system crash (BSOD).
2. **Driver Signature Enforcement**: Its driver signatures frequently conflict with UEFI Secure Boot and modern Windows driver policies, causing installation failures.
3. **Small Buffer Size**: The default 1 KB buffer easily overflows during continuous high-baud-rate or burst transmissions.
4. **Maintenance**: Upstream development has been inactive for an extended period.

VSerial addresses these issues by using Microsoft's **User-Mode Driver Framework 2.0 (UMDF 2.0)**. The driver executes inside the user-mode driver host process (`WUDFHost.exe`), isolating any driver faults from the OS kernel. The in-memory buffer is expanded to **128 KB** per direction, and ports can be added or removed dynamically without restarting the system.

---

## Features

- **In-Memory Null-Modem Emulation**: Direct memory transfer between paired ports with standard serial event support (`WaitCommEvent`), read/write timeouts, full `BREAK` signal handling (transmit pause/resume, `EV_BREAK`, and clear-on-read `CE_BREAK`), and immediate character transmission.
- **Exclusive Port Access**: Atomic `EvtDeviceFileCreate` exclusivity prevents multiple processes from opening the same COM port simultaneously (`ERROR_ACCESS_DENIED`).
- **Hardware & Software Flow Control**: Interlocked signal lines (RTS <-> CTS, DTR <-> DSR/DCD), blocking handshake gating (`CTS`/`DSR`/`DCD` and automatic watermark-driven `RTS`/`DTR` control), and `XON`/`XOFF` software flow control.
- **128 KB Ring Buffer with Write Backpressure**: Bi-directional ring buffer with a FIFO pending write queue and write timeout support to prevent silent data loss under burst transfers.
- **Crash-Resistant**: Runs under UMDF 2.0 in user space; cannot crash the Windows kernel.
- **Dynamic Device Management**: Add, query, and remove ports at runtime via Windows SetupAPI and CfgMgr32, with real Windows DriverStore installation status detection.
- **Management Options**: WPF desktop interface (with English/Chinese hot-switch localization, live monitor panel, enable/disable toggle, JSON profile export/import, row-level delete, and real-time Pair ID / port conflict validation) and scriptable console CLI.
- **Live Port Monitoring & Baudrate Emulation**: Non-intrusive read-only monitor channel (`\\.\COMx\monitor`) reporting open state, frame format, RX/TX byte counters and live rates, `RTS`/`CTS`/`DTR`/`DSR`/`DCD`/`BRK` indicators, and hold reasons; optional strict baudrate pacing (10 bits/byte token bucket) for timing-sensitive protocols like Modbus RTU.
- **Multi-Topology Virtual Routing**: General UMDF 2.0 router supporting `Pair` (`1↔1`), `Loopback` (self-loop), `Split` (`1→N` broadcast), `Join` (`N→1` aggregation), and `Bundle` (`N↔N` shared bus) with up to 16 member ports per channel.
- **Hardware COM Port Bridging**: Asynchronous overlapped bridge engine (`HardwarePortBridgeService`) allowing `Split` to share 1 real hardware COM port across multiple apps and `Join` to aggregate multiple hardware COM ports into 1 virtual COM port, with automatic baudrate/frame-format sync.

---

## Screenshots

### Desktop GUI
![VSerial GUI](docs/pic1.png)

### Command-Line Interface
![VSerial CLI](docs/pic2.png)

---

## Installation

Download the release packages from [Releases](https://github.com/sastar/VSerial/releases):

- **Installer** (`VSerial-Setup-v2.3.1-x64.exe`): Installs the driver, desktop app, and configures system `PATH`.
- **Portable** (`VSerial-v2.3.1-Portable-x64.zip`): Extract-and-run standalone package (requires .NET 8.0 Desktop Runtime).

---

## CLI Usage

> Note: Hardware management requires an elevated terminal (Run as Administrator).

### Check driver status & lifecycle
```cmd
vserial.exe status
vserial.exe driver status
vserial.exe driver install
vserial.exe driver uninstall
```

### Add a port pair
```cmd
# Standard command (add --emulate-baud for strict baudrate pacing)
vserial.exe pair add --id 1 --portA COM10 --portB COM11
vserial.exe pair add --id 2 --portA COM12 --portB COM13 --emulate-baud

# Enable / disable an existing pair without deleting it
vserial.exe pair enable --id 1
vserial.exe pair disable --id 1

# Shortcut (auto-assigns Pair ID)
vserial.exe create COM10 COM11

# Shortcut (explicit Pair ID)
vserial.exe create 1 COM10 COM11
```

### List port pairs
```cmd
vserial.exe pair list
# Shortcut
vserial.exe list
```

### Remove port pairs
```cmd
vserial.exe pair remove --id 1
vserial.exe delete 1

# Remove all port pairs
vserial.exe pair remove --all
vserial.exe delete all
```

### Multi-topology channels & hardware bridge
```cmd
# Self-loopback port
vserial.exe loopback COM30

# 1->N Split broadcast (add --physical to share a real hardware port)
vserial.exe split COM40 COM41 COM42
vserial.exe split COM3 COM10 COM11 --physical

# N->1 Join aggregation (add --physical to aggregate multiple hardware ports)
vserial.exe join COM50 COM51 --to COM52
vserial.exe join COM3 COM4 --to COM10 --physical

# N<->N Shared bus
vserial.exe bundle COM60 COM61 COM62

# Run foreground bridge daemon for a hardware-backed channel
vserial.exe bridge --id 2
```

### Live monitor & profile backup
```cmd
# Live monitor port status, rates, and signal lines (500ms refresh)
vserial.exe monitor COM10

# Export / import port pairs configuration (JSON)
vserial.exe export pairs.json
vserial.exe import pairs.json
```

---

## Testing

### .NET Unit Tests
Run unit tests for `VSerial.Core` (94 tests) and `VSerial.UI` ViewModels (36 tests):

```powershell
dotnet test tests\VSerial.Core.Tests\VSerial.Core.Tests.csproj
dotnet test tests\VSerial.UI.Tests\VSerial.UI.Tests.csproj
```

### Python End-to-End Serial Tests
A Python test script is available in `tests/test_serial_pair.py`:

```bash
pip install pyserial
python tests/test_serial_pair.py --portA COM10 --portB COM11
```

The script verifies:
- Bidirectional full-duplex text transmission
- 32 KB burst buffer transfer and 1 MB / 2 MB full-duplex streaming with MD5 integrity
- RTS/CTS and DTR/DSR flow control state transitions
- Hardware (RTS/CTS) and software (XON/XOFF) flow control blocking and recovery
- 256 KB write backpressure (zero loss), dual-port `rtscts` auto-readiness, and `BREAK` pause / `CE_BREAK` reporting
- Non-intrusive `\\.\COMx\monitor` concurrent metrics polling and 9600 bps strict baudrate pacing timing verification

GUI/Qt compatibility and exclusive access can be verified with:
```bash
python tests/test_gui_compatibility.py COM10
```

Throughput and round-trip latency benchmarking can be run with:
```bash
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
# Default: build driver, publish CLI/GUI, and create installer package
pwsh -File .\scripts\build_release.ps1

# Include portable zip package:
pwsh -File .\scripts\build_release.ps1 -BuildPortable

# Skip installer and build portable zip package only:
pwsh -File .\scripts\build_release.ps1 -SkipInstaller

# Custom version override (defaults to Directory.Build.props):
pwsh -File .\scripts\build_release.ps1 -Version 2.1.0
```

Artifacts are placed in the `dist/` directory.

---

## License

[MIT](LICENSE)
