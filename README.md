# CleanTB 🪟⚡

> **Ultra-Lightweight, Standalone Windows Taskbar Customizer & System Monitor**  
> *Minimal Footprint • Pure Native Win32 • < 0.1% CPU • Zero Telemetry*

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011-0078D6?logo=windows)](https://github.com/GHOSTIEx9/CleanTB)
[![Runtime](https://img.shields.io/badge/.NET-8.0--windows-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![Memory Footprint](https://img.shields.io/badge/RAM-Low%20Footprint-brightgreen)](#-performance--efficiency)
[![CPU Usage](https://img.shields.io/badge/CPU-%3C0.1%25-brightgreen)](#-performance--efficiency)
[![Telemetry](https://img.shields.io/badge/Telemetry-Zero%20Telemetry-success)](#-privacy--code-signing-policy)
[![Code Signing](https://img.shields.io/badge/Code%20Signing-Policy-blue)](CODE_SIGNING.md)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

---

## 📖 Overview

**CleanTB** is an original, ultra-lightweight standalone application built to give you complete visual control over your Windows taskbar while providing live system telemetry right where you need it.

Engineered around native Win32 APIs and `ExplorerTAP.dll`, CleanTB delivers crystal-clear taskbar styling, real-time CPU/RAM/GPU/network stats, optional on-demand hardware temperatures with smart thermal accents, and wireless device battery tracking in one portable single-file executable.

---

## ✨ Features

### 🪟 Pure Taskbar Styling
- **Clear (100% Transparent)**: Removes the taskbar background completely, letting your desktop wallpaper shine through from edge to edge.
- **Blur**: Classic frosted glass aesthetic.
- **Acrylic**: Fluent Windows 11 backdrop blur with soft lighting diffusion.
- **Tinted Dark / Light**: Semi-transparent dark or light tints for optimal contrast against bright or busy wallpapers.
- **Hide Top Border Line**: Removes the thin 1px line that Windows 11 draws across the top of the taskbar.
- **Multi-Monitor Support**: Automatically themes both your primary taskbar and all connected secondary monitor taskbars.
- **Elevated-Safe Taskbar Bridge**: Automatically pairs Administrator startup privileges (for instant sensor toggling without restarting) with a trimmed ~1–3 MB standard-privilege `--tap-worker` bridge so every taskbar mode keeps working seamlessly.
- **Fullscreen & Aero Peek Safe**: Automatically hides during fullscreen games/videos (including browser fullscreen playback) and stays visible when hovering taskbar window thumbnails.
- **Explorer Crash Recovery**: Automatically detects if Windows Explorer restarts and instantly restores your chosen theme.

---

### 📊 Real-Time Taskbar Hardware Stats & Temperatures HUD
- **Live Network Speed (Task Manager Synced)**: Real-time download and upload speeds via native Win32 `GetIfTable2` hardware NIC filtering (excluding virtual/loopback/tunnel duplicates), formatted in **Kbps / Mbps** to match Task Manager — with a 1-click **`bps` / `B/s`** switcher (`KB/s` / `MB/s`). Optional direction arrows (`▲` / `▼`) or `DN` / `UP` prefixes.
- **Task Manager-Matched Utilization**: Automatically matches Windows Task Manager's CPU formula for your OS build (`% Processor Time` via `GetSystemTimes` on Windows 11 24H2 KB5058411+ / 25H2 / 26H2, and `% Processor Utility` on Windows 10 / earlier 11), rounded physical memory load for **RAM %**, and all-engine per-GPU max aggregation for **GPU %** (covering 3D, Copy, Video Decode/Encode, and Compute).
- **Compact Inline Temperatures (CPU, GPU & DDR3/DDR4/DDR5 RAM)**:
  - Enabled automatically on boot across laptops, desktops, and handheld PCs (GPU works natively; built-in signed `PawnIO` auto-starts and self-repairs on startup without download prompts, with native Windows Thermal Zone / ACPI fallback if hardware MSRs are restricted).
  - Toggle **CPU**, **GPU**, or **RAM** anytime from the flyout — changes persist across reboots and executable updates.
  - Supports native Windows WDDM (`D3DKMT`) / NVIDIA `NVAPI` / AMD `ADL2` / Intel iGPU LHM fallback for GPU, built-in signed `PawnIO` (`LibreHardwareMonitorLib` + direct architectural Intel MSR `0x1A2`/`0x1B1`/`0x19C` & AMD SMN + `RAMSPDToolkit-NDD`) for Intel Core / Core Ultra / Core 120U & AMD Zen 1–5 / Ryzen AI + RAM SPD, expanded PDH High-Precision / CIM / ACPI Windows Thermal Zones, plus automatic zero-config bridges for **HWiNFO64**, **Core Temp**, **AIDA64**, and **LibreHardwareMonitor / OpenHardwareMonitor**.
- **Smart Thermal Warning Accents**: Color-coded degree readouts highlight **Normal** (ice-cyan), **Warm** (amber), and **Hot** (coral-red) component temperatures with per-component thresholds and **°C / °F** switching.
- **100% Transparent Canvas & Clock-Matched Typography**: Matches Windows 11 `Segoe UI Variable Small` with a subtle 1px drop shadow and full Per-Monitor DPI scaling (100%–200%+).
- **Interactive**: Double-click the hardware HUD to launch Windows Task Manager (`taskmgr.exe`).

---

### 🔋 Wireless Device Battery HUD
- **Live Peripheral Battery Levels (Bluetooth + 2.4 GHz USB Dongles)**: View battery percentages right on the taskbar across standard Bluetooth and major 2.4 GHz USB receivers:
  - 🎧 **Wireless Headphones & Earbuds**: Bluetooth + SteelSeries Arctis/Nova, Turtle Beach Stealth Pro II / 700 Gen 3 / Atlas Air, ASUS ROG Strix Go 2.4 / Cetra SpeedNova / Delta II, Corsair Void/HS70/HS80/Virtuoso, HyperX Cloud/Flight/Alpha, Razer BlackShark/Barracuda, Logitech G PRO/G533/G733/G933/Astro A50, EPOS H3PRO, Sony INZONE Buds, Audeze Maxwell, JBL Quantum, Skullcandy PLYR
  - 🖱 **Wireless Mice**: Bluetooth + Logitech Lightspeed/Unifying/Bolt (HID++), Razer HyperSpeed, ASUS ROG/TUF & OMNI Receiver, SteelSeries Rival 3/Aerox/Prime, Redragon (CompX), Pulsar, VXE, ATK, Lamzu, MCHOSE, Glorious, Dareu, Rapoo, Keychron 8K, Endgame Gear, Finalmouse, VAXEE, Attack Shark (Beken), WLMouse, AJAZZ
  - ⌨ **Wireless Keyboards**: Bluetooth + Logitech Unifying/Bolt, ASUS ROG OMNI (Azoth/Falchion/Scope II), AULA, CompX 2.4 GHz, MCHOSE, Rapoo & HID Battery `0x85`
  - 🎮 **Wireless Game Controllers**: Xbox XInput/Bluetooth, Sony DualSense / DualSense Edge / DualShock 4 (+ `CUH-ZWA1` dongle), GameSir (`0xFF7A` & XInput), FlyDigi, BEITONG, Nintendo Switch Pro / Joy-Con, 8BitDo
- **Modern Sticky Quick-Settings Flyout**: Pure Win32 + DWM Acrylic + GDI+ Windows 11 flyout with automatic Dark/Light theme & Windows accent color, draggable anywhere on screen, sticky toggles, and **Enter** / **Esc** / outside-click dismiss.
- **Real-Time Auto-Refresh**: Uses Windows `WM_DEVICECHANGE` and non-blocking overlapped native Win32 HID polling to detect connections and disconnections cleanly.
- **Perfect Icon Alignment & Filters**: Custom-calibrated Segoe Fluent Icons with per-category tray toggles.
- **Interactive**: Double-click the battery HUD to open Windows Bluetooth settings (`ms-settings:bluetooth`).

---

### ↔️ Independent Placement & Custom Dragging
- **Dock Separately**: Dock Hardware Stats (Left by default on fresh launch), Wireless Device Batteries, and Music Controls independently to the **Left** (empty taskbar space) or **Right** (next to the system tray).
- **Free Drag & Drop**: Drag any HUD anywhere on screen; positions are remembered across reboots.

---

### 🎵 Taskbar Music Controls
- **Quick Controls**: Previous, Play/Pause, and Next buttons right on the taskbar — works with Spotify, YouTube, Apple Music, VLC, and more.
- **Duration Line & Hover Info**: Shows a thin progress line underneath while playing (when supported by the player), plus song title, artist, and time on hover.
- **Auto-Hide Option**: Can stay visible or automatically hide when nothing is playing.

---

### ⚡ Quick & Simple Controls
- **Black & White CleanTB Logo**: Embedded directly inside the standalone `.exe` for crisp display in both the system tray and flyout header.
- **Left-Click Tray Icon**: Instantly toggle between **Clear** (Transparent) and **Normal** Windows mode.
- **Right-Click Tray Icon or HUD**: Opens the draggable Windows 11 Quick-Settings flyout with taskbar modes, live stats & speed units (`bps` / `B/s`), temperatures (`°C` / `°F`), device filters, placement controls, **`Auto Update`** toggle, and **`Updates`** check.
- **1-Click Delta Updates & Auto-Update Toggle**: Checks GitHub Releases and performs content-defined **delta updates** (`FastCDC` + HTTP Range partial transfers with automatic SHA-256 verification and full-download fallback), downloading only changed blocks instead of re-downloading the entire app every release, with a dedicated **Auto Update** pill beside **Updates**.
- **Start with Windows**: Automatically enabled on first launch via a battery-safe elevated logon task so CleanTB boots cleanly with full sensor and taskbar support without repeated UAC prompts.

---

## ⚡ Performance & Efficiency

CleanTB keeps resource usage ultra-low by keeping heavy sensor engines completely unloaded unless enabled:

| Metric | CleanTB Design |
| :--- | :--- |
| **Memory Footprint** | **On-demand**: thermal engine unloaded until toggled on; working-set compaction & trimmed TAP bridge (~1–3 MB worker) |
| **CPU Utilization** | **< 0.1%** (event-driven message loop + 1s lightweight native Win32 polling) |
| **Disk I/O** | **0 KB/s** (no background logging or telemetry) |
| **Network Usage** | **0 KB/s** (offline except optional GitHub Releases update check) |
| **Portable Packaging** | **Zero folder clutter**: both **`CleanTB.exe`** (standalone) and **`CleanTB-Portable.exe`** (~6 MB with 1-click `.NET 8` setup if needed) store `config.json`, logs, and extracted runtime files cleanly in `%LOCALAPPDATA%\CleanTB` |

---

## 🎮 How to Use

CleanTB runs quietly in your **System Tray** (near the clock):

- **Left-Click the Tray Icon**: Toggles between Clear (Transparent) and Normal mode.
- **Right-Click the Tray Icon (or either HUD)**: Opens the draggable Windows 11-style CleanTB flyout:
  - Change style: **Clear**, **Blur**, **Acrylic**, **Dark Tint**, **Light Tint**, **Default**
  - Adjust **Hardware Stats**: Toggle **DL Speed**, **UL Speed**, **Arrows**, **`bps` / `B/s`**, **CPU %**, **RAM %**, **GPU %**, **Temperatures (`CPU`, `RAM`, `GPU`, Colors, `°C`/`°F`)**, or dock **L / R**
  - Adjust **Device Batteries**: Toggle **Headset**, **Mouse**, **Keyboard**, **Controller**, **Other**, **Demo**, or dock **L / R**
  - Toggle **Hide Top Border Line**, **Start with Windows**, and **Auto Update**
  - **Exit**: Safely restores standard Windows taskbar appearance and closes cleanly

---

## 📦 Download & Run

Choose whichever release package fits best (both support all CleanTB features and seamless in-place updates):

- **`CleanTB.exe`** (~73 MB) — **Full Standalone Build** (100% self-contained with `.NET 8` bundled; works offline out of the box).
- **`CleanTB-Portable.exe`** (~6 MB) — **Lightweight Portable Build** (uses system `.NET 8 Desktop Runtime` when present, or downloads and installs it automatically in **1 click** with zero extra steps).

1. Download **`CleanTB.exe`** or **`CleanTB-Portable.exe`** from the [Releases](https://github.com/GHOSTIEx9/CleanTB/releases) page.
2. Double-click the executable anywhere and approve the Windows UAC prompt (CPU & DDR3/DDR4/DDR5 RAM temperature sensors via signed `PawnIO` are built directly into CleanTB with no extra download prompts).
3. CleanTB launches cleanly into your system tray without generating `config.json` or `.dll` files next to the app.
   * *Tip: **Start with Windows** is enabled by default so CleanTB launches cleanly on boot without prompting UAC (you can toggle it anytime in the flyout).*

---

## 🛠️ Building from Source

### Prerequisites
- Windows 10 (1809+) or Windows 11
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Build Steps

```powershell
# Clone the repository
git clone https://github.com/GHOSTIEx9/CleanTB.git
cd CleanTB

# Build & publish single-file standalone executable
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish_sc
```

---

## 🔐 Privacy & Code Signing Policy

CleanTB is built with a strict privacy-first design:
- **Zero Telemetry or Analytics**: CleanTB never tracks, collects, or uploads user data or analytics.
- **GitHub-Only Network Access**: Network requests are exclusively restricted to querying public GitHub Releases API for update checks (and downloading user-approved updates or 1-click `.NET 8` runtime setup in Portable mode when missing; Auto Update can be toggled off anytime in the tray menu).
- **Local Storage**: All settings are stored cleanly inside `%LOCALAPPDATA%\CleanTB\config.json` (zero files generated next to the app).
- **Code Signing Policy & Privacy**: See [PRIVACY.md](PRIVACY.md) and our [Code Signing Policy](CODE_SIGNING.md) for build provenance, signing governance, and third-party upstream checksums.

---

## 📄 License

This project is licensed under the [MIT License](LICENSE).
