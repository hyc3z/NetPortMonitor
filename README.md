<div align="center">

# NetPortMonitor

**A lightweight, native Windows 11 taskbar monitor for live TCP/UDP connections, remaining dynamic ports, and per-process socket usage.**

English | [简体中文](README.zh-CN.md)

</div>

---

## Screenshots

### Taskbar Widget
Crisp DirectWrite-rendered widget docked directly inside the Windows 11 taskbar (`Shell_TrayWnd`), adapting automatically to high DPI, Dark/Light taskbar themes, and adjacent tray widgets.

![Taskbar Widget](assets/taskbar.png)

### Real-Time Flyout Panel
Left-click the taskbar widget to inspect remaining TCP/UDP dynamic ports, connection states, live failure/retransmit rates, per-process usage, and per-process remote `IP:Port` breakdowns.

<img src="assets/flyout.png" alt="Real-Time Flyout Panel" width="460" />

---

## Why NetPortMonitor?

Windows intermittent network dropouts are often caused by **ephemeral port exhaustion** (`Tcpip` Event ID `4231` for TCP / `4266` for UDP) or runaway background apps leaking sockets (`CLOSE_WAIT`, `SYN_SENT`, or `TIME_WAIT` storms).

**NetPortMonitor** sits quietly in your Windows taskbar (~236 KB single-file executable) and calls native `iphlpapi.dll` APIs directly (< 1 ms per poll, zero shell-outs) so you can always see:

- **How many connections are active** right now (and instant color alerts when port pressure or failed connection rates spike).
- **How many TCP & UDP dynamic ports remain** from your system's actual `dynamicport` range (excluding `excludedportrange` reservations).
- **Which processes are using them**, with one-click drill-down into each process's top remote `IP:Port` targets and states.

---

## Features

- **Native Windows 11 Taskbar Docking**
  - Renders as a `WS_CHILD | WS_EX_LAYERED` child of `Shell_TrayWnd` with DirectWrite (`TextFormattingMode.Display`) and pixel-snapped vector strokes.
  - Auto-repositions beside `TrayNotifyWnd` and sibling right-docked widgets, and recovers automatically if Explorer restarts (`TaskbarCreated`).
  - Dynamic warning colors: normal white/dark → amber (≥ 35% pool or ≥ 10 fails/s) → orange (≥ 60%) → red (≥ 80% or ≥ 30 fails/s).
  - Three taskbar display modes: **Total Count** (`289`), **Used / Remaining** (`186/55k`), or **Usage %** (`0.3%`).
- **Real-Time Flyout Dashboard**
  - Separate **TCP** & **UDP** remaining ephemeral port cards with exact OS range and `TcpTimedWaitDelay` display.
  - Live TCP state breakdown (`Established`, `TIME_WAIT`, `CloseWait`, `SynSent`, `Listen`) plus per-second `Active Opens`, `Failed Connects`, and `Retransmits` from `GetTcpStatisticsEx`.
  - Process ranking with **merge by process name** (`chrome (×4)`), sort modes (`Total`, `TCP`, `UDP`, `Abnormal`), instant search filter, and a dedicated kernel `TIME_WAIT` row.
  - Click any process row to view its **Top Remote Endpoints (`IP:Port` + state counts)** live.
  - Supports **Pin on top**, configurable refresh intervals (`1s / 2s / 5s`), and **Launch at startup** (`HKCU\...\Run`).

---

## Requirements

- **Windows 10 / Windows 11** (x64)
- [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)

---

## Download / Build

### Pre-built Binary
Download `NetPortMonitor.exe` from [Releases](../../releases) and run it directly — no installer required.

### Build from Source

```powershell
git clone https://github.com/hyc3z/NetPortMonitor.git
cd NetPortMonitor
dotnet publish -c Release -r win-x64 --no-self-contained -o .\publish -p:DebugType=None -p:DebugSymbols=false
```

The single-file executable will be generated at `.\publish\NetPortMonitor.exe`.

---

## Usage

| Action | Behavior |
|---|---|
| **Hover** taskbar widget | Shows native tooltip with total connections, remaining TCP/UDP dynamic ports, and Top 3 processes |
| **Left-click** taskbar widget | Toggles the real-time Flyout panel |
| **Right-click** taskbar widget | Quick menu for taskbar display format, Launch at startup, and Exit |
| **Click** a process row in Flyout | Expands live top remote `IP:Port` connections for that process |
| **Pin (`📌`)** in Flyout header | Keeps the panel open on top while you work in other apps |

---

## Project Structure

```text
├── App.xaml / App.xaml.cs          # Single-instance lifecycle, polling timers, dark context menu
├── Native/
│   ├── IpHlpApi.cs                 # P/Invoke: GetExtendedTcpTable (v4/v6), GetExtendedUdpTable (v4/v6), GetTcpStatisticsEx
│   └── Win32Taskbar.cs             # P/Invoke: Shell_TrayWnd docking, UpdateLayeredWindow, DPI, DWM rounded corners
├── Services/
│   ├── NetworkMonitorService.cs    # Fast socket aggregator, dynamic/excluded port range reader, PID name cache
│   ├── NetworkSnapshot.cs          # Snapshot & per-process data models
│   └── SettingsStore.cs            # JSON settings persistence & HKCU autostart helper
└── UI/
    ├── TaskbarWidget.cs            # DirectWrite + pixel-snapped taskbar child widget & tooltip
    └── FlyoutWindow.xaml(.cs)      # Windows 11 dark-mode real-time monitor flyout
```

---

## License

[MIT](LICENSE)
