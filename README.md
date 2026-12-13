# NullSuite

A lightweight, native Windows (`#00FFFF` cyberpunk cyan) hardware display and audio visualization suite built in C# (.NET Framework 4.x — zero external runtimes required).

---

## Apps Included

### 1. **NullHUD** (`NullHUD/`)
A 100% standalone, native pure-C# dual case LCD engine (zero external `trofeo_lcd` binaries, zero `.layout`/`.profile` wrappers):
- **Native Hardware Drivers Built-In:** Directly drives both the **Thermalright Trofeo Vision 9.16 (`1920×462` WinUSB `0416:5408` LY bulk protocol)** and **Lovingcool AIO (`480×480` USB-CDC serial)** in parallel from a single `NullHUD.exe` + dark-cyan Control Center (`--ui`).
- **Unified Cyberpunk `#00FFFF` Glass Theme on Both Displays:** Synced `15 FPS` idle / `25 FPS` active refresh rates, smooth frosted-blur transitions, live local weather (`wttr.in`), live Network & Disk I/O, auto-detected CPU & GPU (NVIDIA NVML + AMD ADL2 + Ryzen PawnIO).
- **Native Music Card + Live 25 FPS CAVA Visualizer (Full Unicode / Khmer Support):** Renders album cover, properly shaped Khmer/Unicode/Latin track metadata (`Khmer UI` / `Segoe UI` via Windows Uniscribe), progress bar, and live 25 FPS WASAPI loopback FFT bars natively on **both** displays — never drops to a bare spectrum screen.
- **Process-Locked Gaming Mode:** Locks both screens into Gaming Telemetry (live RTSS/ADL FPS + 60s graph + GPU/CPU/RAM cards) while a game process (e.g. Wuthering Waves, Valorant, Steam/Epic/Riot titles) is running, even when GPU usage drops in menus or loading screens, while excluding Wallpaper Engine GPU load.
- **Auto Monitor-Sleep Sync (Twinkle Tray / Windows Display Power):** Automatically blanks both case screens on monitor-off or Windows sleep and restores them immediately on wake.

![NullHUD Control Center](docs/nullhud_control_center.png)

---

### 2. **NullBeat** (`NullBeat/`)
A 60 FPS desktop monitor music visualizer matching the same dark-glass `#00FFFF` cyberpunk aesthetic:
- **Live 96-bar WASAPI Loopback FFT Spectrum** + **Windows Media Session** album art, track info, progress bar, and playback controls.
- **3 Visualizer Styles (`V`):** Cyber Bars (with reflections & peak caps), Mirror Wave, and symmetric Radial Ring around circular album art.
- **4 Color Themes (`M`):** Pure Cyan (`#00FFFF`), Adaptive Album Art, Matrix Green, and Neon Violet.
- **3 Backgrounds (`G`):** Matrix Rain + Cover Glow, Blurred Album Art, or Pure Black (OLED).
- **60 FPS at Native 1440p Fullscreen:** Pre-baked `Format32bppPArgb` background cache, cached album art, and pre-rendered Matrix glyph sprites.
- **Built-in YouTube Music Phone Remote (`nullbeat.local`):** Includes an in-process HTTP + WebSocket server, `nullbeat.local` mDNS responder (port `8765`), mobile PWA UI (`NullBeat\web\`), and Chrome/Edge extension (`NullBeat\extension\`) — control playback, queue, search, and Windows master volume directly from your phone over Wi-Fi (`R` opens the QR connect view).
- **Monitor & UX Features:** Multi-monitor snap (`1` / `2`), Fullscreen (`F11` / double-click), Borderless draggable/resizable mode (`B`), Always on Top (`T`), and auto-hiding HUD + mouse cursor after 2.4s idle.

| Cyber Bars | Mirror Wave | Radial Ring |
| :---: | :---: | :---: |
| ![Cyber Bars](docs/nullbeat_bars.png) | ![Mirror Wave](docs/nullbeat_mirror.png) | ![Radial Ring](docs/nullbeat_radial.png) |

---

## Building & Installing from Source (Windows 10 / 11)

No Visual Studio or SDK installation is needed — both apps compile directly with Windows' built-in `.NET Framework 4.x` C# compiler (`csc.exe`):

```powershell
# Clone the repo
git clone https://github.com/Siekpheng/NullSuite.git
cd NullSuite

# One-step NullBeat install (builds NullBeat\NullBeat.exe + creates Start Menu shortcut)
powershell -ExecutionPolicy Bypass -File .\NullBeat\install.ps1

# One-step NullHUD install (builds NullHUD\NullHUD.exe + Start Menu shortcut + TrofeoLCD startup task)
powershell -ExecutionPolicy Bypass -File .\NullHUD\install.ps1

# Or build binaries only without shortcuts/tasks:
powershell -ExecutionPolicy Bypass -File .\NullBeat\build.ps1
powershell -ExecutionPolicy Bypass -File .\NullHUD\build.ps1
```

### YouTube Music Phone Remote Setup (Included in `NullBeat/`)
1. Run `.\NullBeat\install.ps1` and launch **NullBeat** (allow Private network access in Windows Firewall if prompted).
2. In Chrome or Edge on the PC, open `chrome://extensions` (or `edge://extensions`), enable **Developer mode**, click **Load unpacked**, and select the cloned `NullBeat\extension` folder.
3. Open [music.youtube.com](https://music.youtube.com) on the PC, then open `http://nullbeat.local:8765` on your phone (or press `R` inside NullBeat for the QR code).

## NullBeat Keyboard Shortcuts

| Key | Action |
| :--- | :--- |
| `V` | Cycle Visualizer Style (Bars / Mirror / Radial) |
| `M` | Cycle Color Theme (Cyan / Adaptive / Green / Violet) |
| `G` | Cycle Background (Matrix / Cover Blur / Pure Black) |
| `F11` / Double-Click | Toggle Fullscreen |
| `1` / `2` | Move to Monitor 1 or Monitor 2 |
| `B` | Toggle Borderless Window |
| `T` | Toggle Always on Top |
| `H` | Toggle Track Info Card |
| `R` | Show / Open Phone Remote QR Connect |
| `Space` / `←` / `→` | Play/Pause, Previous, Next Track |

## License

MIT License — see [LICENSE](LICENSE).
