# NetSwitch — Ethernet / Wi-Fi Switcher for Windows 11

A tiny, lightweight Windows 11 tray utility for switching between **Ethernet** and **Wi-Fi** in one click, with a smart auto-switch mode for high-speed downloads and a live download/upload speed monitor. It follows the Windows 11 Fluent design language (rounded flyout, accent tiles, toggle switches, light/dark theme aware).

一个极轻量的 Windows 11 任务栏托盘小工具：一键在 **以太网** 和 **Wi-Fi** 之间切换，支持高速下载时自动切换到 Wi-Fi 的智能模式，并实时显示下载/上传网速。界面采用 Windows 11 原生 Fluent 风格（圆角弹出面板、强调色卡片、胶囊开关，自动跟随系统浅色/深色主题）。

---

## Features / 功能特性

### English
- **Dual-select network tiles** — both tiles lit = *Smart decision* mode (both NICs stay enabled and the app decides which one carries traffic by route priority); only one tile lit = force that adapter to be preferred. Nothing is disabled at the hardware level.
- **Smart mode** — when both tiles are lit and the smart toggle is on, sustained high download speed on Ethernet (default: > 7 MB/s for ~6 s) automatically raises Wi-Fi priority, and once traffic goes idle (< 1.5 MB/s for ~16 s) it switches back to Ethernet.
- **Fast switching** — only interface route metrics are changed (no adapter enable/disable, no DHCP wait). A switch typically completes in **0.15–0.3 s**.
- **Live speed card** — real-time download and upload rates (auto-formatted KB/s, MB/s, GB/s), refreshed every second while the panel is visible.
- **Native-feeling flyout** — opens from the clicked tray icon position with a smooth slide + fade animation; retracts instantly and flicker-free when it loses focus or Esc is pressed.
- **Crisp HiDPI rendering** — DPI-aware, sharp text at 100% / 150% / 175% scaling.
- **Lightweight** — two small single-file executables built with the .NET Framework already present in Windows 10/11; no installer, no services, no background polling beyond a 1-second tick, almost zero CPU.
- **Multi-language OS friendly** — adapter names and Wi-Fi profile are configurable in `config.ini`.

### 中文
- **双选网卡卡片** — 两个卡片同时点亮 = **智能决策**（两块网卡都保持启用，程序只调整路由优先级来决定出口）；只点亮一个 = 强制优先使用该网卡。全程不禁用网卡硬件。
- **智能模式** — 双亮且打开智能模式开关时，以太网持续高速下载（默认 > 7 MB/s 持续约 6 秒）会自动把优先级切到 Wi-Fi，流量空闲（< 1.5 MB/s 持续约 16 秒）后再自动切回以太网。
- **切换极快** — 只修改接口路由 metric（不启用/禁用网卡、不等 DHCP），实测一次切换约 **0.15–0.3 秒**。
- **实时网速卡片** — 每秒刷新下载/上传速率，自动换算 KB/s、MB/s、GB/s。
- **原生感弹出面板** — 从点击的托盘图标位置平滑上滑+淡入展开；失焦或按 Esc 立即收回，无闪烁。
- **高分屏清晰渲染** — 已声明 DPI 感知，在 100% / 150% / 175% 缩放下字体锐利。
- **轻量** — 两个单文件小程序，直接用 Windows 10/11 自带的 .NET Framework 编译；无安装包、无系统服务，空闲几乎零 CPU。

---

## Requirements / 环境要求

- Windows 10 / 11 (x64)
- Both an Ethernet adapter and a Wi-Fi adapter
- Saved Wi-Fi profile (for the Wi-Fi adapter)
- Administrator rights only during installation (to register elevated scheduled tasks that apply `netsh` metric changes)
- No extra software: uses the built-in .NET Framework 4.x (`csc.exe` is only needed if you rebuild from source)

---

## Quick Start / 快速开始

### Option A — Use the prebuilt binaries / 直接用预编译版本（推荐）

1. Download or clone this repository.
2. Edit `bin\config.ini` to match your adapter names and Wi-Fi profile (see [Configuration](#configuration--配置)).
3. Right-click **PowerShell** → **Run as administrator**, go to this folder and run:

   ```powershell
   .\install.ps1
   ```

   This registers three scheduled tasks (`NetSwitch_Toggle`, `NetSwitch_WiFi`, `NetSwitch_Ethernet`), adds the tray app to startup, and launches it.
4. Look for the tray icon (green Ethernet / blue Wi-Fi / gray disconnected) in the taskbar — if it is hidden under `^`, drag it onto the taskbar or enable it in *Settings → Personalization → Taskbar → Other system tray icons*.

### Option B — Build from source / 从源码编译

```powershell
.\build.ps1
.\install.ps1   # in an elevated PowerShell
```

`build.ps1` compiles `src\NetSwitchCore.cs` and `src\NetSwitchTray.cs` with the system C# compiler into `bin\`.

---

## Usage / 使用方法

| Action | What it does | 说明 |
| --- | --- | --- |
| Left or right click the tray icon | Open the panel anchored to the icon | 左/右键点击托盘图标，打开面板 |
| Click a tile when both are lit | That adapter becomes exclusive (only that tile stays lit) and gets priority | 双亮时点某块 → 独占该网卡并优先使用 |
| Click the unlit tile | Both tiles light up → Smart decision mode; the clicked adapter gets priority | 单亮时点另一块 → 恢复双亮智能决策，且该网卡优先 |
| Click the lit-only tile | No-op (at least one adapter must stay selected) | 只剩一块亮时再点它 → 无操作 |
| Toggle **Smart mode** | Enables/disables auto switch-to-Wi-Fi on fast downloads (only active when both tiles are lit) | 智能模式开关（仅双亮时生效） |
| Click outside or press Esc | Instantly hide the panel | 点击面板外或按 Esc → 立即收回 |
| **View log / 查看日志** | Opens `bin\NetSwitch.log` in Notepad for troubleshooting | 打开运行日志 |
| **Exit / 退出** | Quit the tray app (tasks and autostart remain installed) | 退出托盘程序 |

### How the tiles work / 双亮逻辑

- **Both lit — 智能决策 (Smart decision)**: both adapters stay enabled; route priority is managed by the app (Ethernet preferred by default, Wi-Fi raised during fast downloads when Smart mode is on). Subtitles show *In use* / *Standby* with the current link speed.
- **Only Ethernet lit / 只亮以太网**: Ethernet has priority; Wi-Fi stays enabled but lower priority.
- **Only Wi-Fi lit / 只亮 Wi-Fi**: Wi-Fi has priority; Ethernet stays enabled but lower priority.
- The selection is persisted in `bin\selection.txt`.

---

## Configuration / 配置

Edit `bin\config.ini` (UTF-8, plain `key=value` lines):

```ini
ethernetName=以太网
wifiName=WLAN
wifiProfile=YOUR_WIFI_SSID
```

| Key | Meaning | 说明 |
| --- | --- | --- |
| `ethernetName` | Exact Ethernet adapter name shown in Windows (e.g. `以太网`, `Ethernet`, `以太网 2`) | 以太网网卡名称（与系统显示完全一致） |
| `wifiName` | Exact Wi-Fi adapter name (e.g. `WLAN`, `Wi-Fi`, `Wi-Fi 2`) | Wi-Fi 网卡名称 |
| `wifiProfile` | Saved Wi-Fi profile name used when the app needs to reconnect Wi-Fi | 已保存的 Wi-Fi 配置文件名 |

Useful commands / 常用命令:

```powershell
ncpa.cpl                   # see adapter names / 查看网卡名称
netsh wlan show profiles  # see saved Wi-Fi profile names / 查看已保存的 Wi-Fi 名称
```

After changing the config, exit the tray app from its menu and start it again (or re-run `install.ps1`).

---

## How it works / 工作原理

- The tray app (`NetSwitchTray.exe`) is a lightweight WinForms process that shows the panel, samples network speeds, and triggers switches by launching the scheduled tasks.
- The core (`NetSwitchCore.exe`) is started with elevated rights by the scheduled tasks and applies `netsh interface ipv4/ipv6 set interface ... metric=5|50` **in parallel**, so the preferred adapter gets metric 5 and the other gets 50. No adapter is disabled or re-enabled.
- Smart mode samples receive rates per adapter: when Ethernet is active and its own download rate stays ≥ 7 MB/s for ~6 s, Wi-Fi priority is raised; when total download rate stays < 1.5 MB/s for ~16 s, Ethernet priority is restored (with a small cooldown to prevent oscillation).

### Known limitations / 已知限制

- New connections immediately follow the new priority; **already-established connections** (e.g. an in-progress download or long-lived browser connection) may stay on the old adapter until they reconnect. This is the trade-off of not disabling adapters.
- Wi-Fi switching relies on a saved Wi-Fi profile; the app can reconnect it with `netsh wlan connect` if it is not connected.
- Both adapters are expected to be enabled. If you previously disabled one in `ncpa.cpl`, the app will enable it when needed.
- Interface names vary by Windows language, so `config.ini` must match your system.

---

## Uninstall / 卸载

Run in an elevated PowerShell:

```powershell
.\uninstall.ps1
```

It removes the three scheduled tasks, the startup entry, and stops the tray app. Then simply delete the folder.

---

## Troubleshooting / 常见问题

### The tray icon disappeared / 托盘图标不见了

- The installer launches the tray app detached from its own window, and the tray app automatically re-registers its icon if **Explorer (the taskbar) restarts**.
- If the tray app process itself was terminated (for example, an updater killed the process tree it was started from), simply run `bin\NetSwitchTray.exe` again, or sign out and sign back in. The scheduled tasks (`NetSwitch_WiFi`, `NetSwitch_Ethernet`, `NetSwitch_Toggle`) live in Task Scheduler and are not affected by app updates or terminal closures.
- If the icon is only hidden in the `^` overflow area, drag it onto the taskbar or enable it in *Settings → Personalization → Taskbar → Other system tray icons*.

### Switching does not seem to take effect / 切换后感觉没生效

- The app changes route priority only; **already-established connections** stay on the old adapter until they reconnect. New connections use the selected adapter immediately — test with a new download/browser tab rather than an existing speed test or download.
- Make sure both adapters are enabled and `config.ini` names match `ncpa.cpl` exactly.
- Check `bin\NetSwitch.log` (View log in the panel) for switch timings and errors.

---

## License / 许可证

[MIT](LICENSE)
