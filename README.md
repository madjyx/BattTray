<div align="center">

# BattTray

**Ultra-lightweight native Windows 11 system tray battery monitor for wireless gaming peripherals.**

~1–2 MB RAM · 49 KB executable · Zero Electron · Zero overlays · Dynamic auto-discovery

[![Build Windows Binary](https://github.com/madjyx/BattTray/actions/workflows/build.yml/badge.svg)](https://github.com/madjyx/BattTray/actions/workflows/build.yml)
[![Live Docs](https://img.shields.io/badge/Live%20Docs-GitHub%20Pages-4cd18a?style=flat)](https://madjyx.github.io/BattTray/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows 10/11 x64](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D4.svg)](#build-from-source)

[Live Interactive Showcase & Docs](https://madjyx.github.io/BattTray/) · [Features](#features) · [Supported Protocols](#supported-hardware--protocols) · [Build from Source](#build-from-source)

</div>

---

## Why BattTray?

Most wireless peripheral battery utilities ship an entire Electron or WebView2 browser runtime just to poll a few USB/Bluetooth drivers — burning **150+ MB of RAM** in the background and interrupting fullscreen games with toast popups or HUD overlays.

**BattTray** is written directly against native **Win32 APIs** (`Shell_NotifyIconW`, `SetupAPI`, `hid.dll`, `cfgmgr32.dll`, `xinput1_4.dll`, `winmm.dll`) with zero third-party dependencies:

| Metric | **BattTray** | Typical Electron / WebView Monitor |
| :--- | :---: | :---: |
| **Idle RAM (Working Set)** | **~1.6 MB** | ~150 MB (~90× higher) |
| **Executable Size** | **49 KB** (single `.exe`) | ~80–150 MB install |
| **Idle CPU Usage** | **0.0%** | 0.5–3% |
| **Fullscreen Game Disruption** | **Zero** (soft chime only) | Overlays / Windows toasts |
| **Runtime Dependencies** | Built-in Windows `.NET 4.x` | Bundled Chromium + Node.js |

---

## Features

- **Native Windows 11 Fluent System Tray Icons** — Crisp 4× supersampled monochrome silhouettes (**Mouse**, **Keyboard**, **Headset**, **Controller**, **Earbuds**, **Generic Wireless**) with a slim color-coded battery bar underneath, automatically adapting to Windows 11 Dark and Light taskbars.
- **100% Dynamic Auto-Discovery** — Listens to `WM_DEVICECHANGE` (`RegisterDeviceNotificationW`) for HID and Bluetooth arrival/removal. Turn on a controller or connect Bluetooth earbuds and its icon pops onto the taskbar within ~1.5 seconds; turn it off and the icon cleanly disappears.
- **Real-Time Hours, Capacity & Health Tooltips** — Hover any tray icon for live battery percentage, estimated hours remaining (blending rated capacity with your live session discharge rate), battery capacity, live cell voltage (when supported by hardware), and health status.
- **Gamer-Safe Soft Chime Only** — Synthesizes a gentle two-note warm bell chime (E5 → B4 at ≤ 20%) and a calm three-note critical chime (G5 → E5 → B4 at ≤ 10%) in memory via `winmm` `PlaySound` (`SND_MEMORY | SND_ASYNC`). **Zero overlays, zero push/toast notifications, zero focus stealing.** Uses threshold hysteresis so it fires once per discharge cycle.
- **Windows 11 Auto-Pinning & Startup Built-In** — Right-click (or left-click) any icon to toggle **Start with Windows**, **Always Show Icons on Taskbar** (`IsPromoted = 1`), **Fluent Bar vs. Compact %**, **Hide Sleeping Devices**, and **Low-Battery Chime** thresholds (`10% / 15% / 20% / 25%`).

---

## Supported Hardware & Protocols

BattTray automatically discovers and deduplicates multi-transport devices (preferring the richest live protocol available):

| Protocol / Driver | Transport | Telemetry Extracted | Examples |
| :--- | :--- | :--- | :--- |
| **Universal Bluetooth LE & Classic** (`SetupAPI` + `CfgMgr32` `DEVPKEY_Bluetooth_Battery`) | BLE GATT (`0x180F`) & Classic HFP | Exact `0–100%`, live `IsConnected` state | Xbox Wireless Controller, AirPods, Sony WH/WF, Bluetooth mice/keyboards/headsets |
| **Razer Wireless HID** (`VID 0x1532`, 90-byte Feature Report `0x07/0x80`) | 2.4GHz HyperSpeed USB Dongle (+ BLE fallback) | Exact `0–100%`, charging state (`0x07/0x84`), Synapse Chroma-safe 4ms fast polling | Razer Basilisk V3 X HyperSpeed, Viper, DeathAdder, Naga, etc. |
| **Logitech HID++ 2.0** (`VID 0x046D`, `0x1004` Unified Battery / `0x1000`) | BLE, LIGHTSPEED USB, Bolt, Unifying, Wired USB | Exact `0–100%`, live charging/full state | Logitech G515 LS TKL, G Pro X Superlight, G915, MX Master, etc. |
| **HyperX Wireless HID** (`VID 0x03F0` / `0x0951`, `UP 0xFF13`, `0x66` cmds) | 2.4GHz USB Dongle | Connected state (`0x82`), exact `0–100%` + **live mV cell voltage** (`0x89`), charging (`0x8A`) | HyperX Cloud II Core Wireless, Cloud III Wireless, Cloud Alpha Wireless |
| **Sony PlayStation HID** (`VID 0x054C`) | USB & Bluetooth HID | Battery level + charging/full state from raw input reports (`0x01`/`0x31`/`0x11`) | DualSense (`0x0CE6`), DualSense Edge (`0x0DF2`), DualShock 4 (`0x05C4`/`0x09CC`) |
| **SteelSeries Wireless HID** (`VID 0x1038`) | 2.4GHz USB Dongle | Arctis Nova (`0xB0`) & Classic Arctis (`0x06/0x18`) battery + charging state | Arctis Nova 7 / 5 / Pro, Arctis 7 / 9 / 1 / Pro Wireless |
| **Corsair Wireless HID** (`VID 0x1B1C`) | 2.4GHz USB Dongle | Void/HS70 (`0xC9/0x64`) & Bragi/Slipstream (`0x08/0x02/0x0F`) battery + charging | Corsair Void / Pro / Elite, HS70, HS80, Virtuoso, Dark Core |
| **XInput Fallback** (`xinput1_4.dll`) | Xbox 2.4GHz Wireless Adapter | Battery level (`Empty / Low / Medium / Full`) & chemistry (`Alkaline / NiMH`) | Xbox Series / One controllers via USB dongle (deduplicated when on BLE) |

---

## Architecture

```text
BattTray/
├── NativeWin32.cs     # Pure Win32 P/Invoke (Shell_NotifyIconW, SetupAPI, CfgMgr32, HID, WinMM, XInput)
├── DeviceReaders.cs   # Dynamic multi-protocol discovery, deduplication & live drain-rate estimator
├── TrayIcons.cs       # 4x supersampled SDF rasterizer -> premultiplied 32-bit BGRA HICONs
├── ChimeAudio.cs      # In-memory 44.1 kHz PCM warm bell chime synthesizer
├── Program.cs         # Pure Win32 message loop, dynamic tray lifecycle, auto-pinning & INI config
├── build.ps1          # Zero-dependency 1-second compiler script (uses built-in Windows csc.exe)
└── docs/
    └── index.html     # Interactive GitHub Pages showcase & documentation site
```

### How It Stays Under ~2 MB RAM
1. **No UI framework** — No WinForms, no WPF, no Electron, no WebView2. Everything runs on a raw `WNDCLASSEXW` hidden message window and `GetMessageW` loop.
2. **Zero external assets or DLLs** — Icons are rendered procedurally via SDF math into 32-bit DIBs (and old `HICON` handles are immediately destroyed on update); chimes are synthesized into a tiny in-memory WAV buffer.
3. **Aggressive idle trimming** — Polls hardware asynchronously on a ThreadPool worker every 20 seconds (plus instant `WM_DEVICECHANGE` wakeups) and trims memory with `EmptyWorkingSet` once tray icons update.

---

## Build from Source

No Visual Studio or .NET SDK download is required — Windows ships with `csc.exe` (`.NET Framework 4.x`) out of the box:

```powershell
git clone https://github.com/madjyx/BattTray.git
cd BattTray
.\build.ps1
.\BattTray.exe
```

To inspect live detected devices from the command line without launching tray icons:

```powershell
.\BattTray.exe --dump status.txt
Get-Content status.txt
```

---

## Configuration (`batttray.ini`)

Settings are automatically saved beside `BattTray.exe` whenever you change them in the tray menu:

```ini
NumberMode=0       # 0 = Fluent Icon + Battery Bar, 1 = Compact Percentage
ChimeEnabled=1     # 1 = Play soft chime when low, 0 = Muted
LowThreshold=20    # Alert threshold (10, 15, 20, or 25)
AutoPin=1          # 1 = Auto-promote newly discovered icons onto Windows 11 taskbar
HideSleeping=0     # 0 = Show sleeping 2.4GHz dongle devices dimmed, 1 = Hide until awake
```

---

## License

MIT License — see [LICENSE](LICENSE). Built by [Zvonimir Mađarac (@madjyx)](https://github.com/madjyx).
