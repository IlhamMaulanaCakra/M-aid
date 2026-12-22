# M'aid Desktop — Native Windows C# / WPF Multimodal AI Companion

An ultra-lightweight (**~50 MB RAM**), standalone **native Windows desktop companion** built with **C# / WPF (.NET 9)** and **zero external NuGet dependencies**.

Inspired by *Chill with You: Lo-Fi Story* and *Game Booster* sidebars, **M'aid** tucks neatly into a `30px` glowing edge handle on your monitor, watches synchronized rolling mini-clips of your screen, hears your desktop audio via native Win32 COM WASAPI Loopback, listens to your voice via `Alt + V`, and continuously self-learns your habits and preferences offline.

<p align="center">
  <img src="docs/maid-sidebar-preview.png" alt="M'aid Desktop Sidebar Preview" width="360" />
</p>

---

## Architecture Overview

```mermaid
flowchart LR
    Edge["Game Booster Edge Handle (30px)\nAuto-Hide + Peek Toasts"] <--> Sidebar["WPF Slide-Out Sidebar\nM'aid Sprite + Bubble Chatbox"]
    Sidebar --> Win32["Win32 Interop\nAlt+M / Alt+V / Alt+G Ghost Mode\nActive-Window Watcher (0 tokens)"]
    Sidebar --> Clip["Rolling Mini-Clip Buffer\n(640px Keyframes, ~1 MB RAM)"]
    Sidebar --> Audio["Native COM WASAPI Engine\n10s Loopback Ring + Mic Capture\nRMS Silence-Skip"]
    Sidebar --> Learn["3-Layer Self-Learning Engine\nAmbient Habits + Implicit Feedback\nBackground Reflection"]
    Sidebar --> Store["Offline JSON State\n(%LocalAppData%\\MaidDesktop)"]
    Clip --> Gemini["Google AI Studio (Gemini Multimodal)\n503/429 Backoff + Live Model Fallback"]
    Audio --> Gemini
    Learn --> Gemini
```

## Engineering Highlights
- **~50 MB RAM Footprint & Zero NuGet Bloat:** Runs purely on built-in `net9.0-windows` (WPF + WinForms `NotifyIcon` + `System.Drawing` + `HttpClient` + Win32/COM P/Invoke). No Electron (~350 MB+), no Node server, no FFmpeg.
- **2-Mode Synchronized Mini-Clip Vision (`Services/ScreenCaptureService.cs`):**
  - **Manual (`Alt + M` / `👁 Look`):** Instantly snapshots the last **~8 seconds** (up to 4 chronological keyframes + 8s desktop audio) from RAM—zero wait time.
  - **Automatic Timely Glance (`30s`, `60s`, etc.):** Samples up to **5 chronological keyframes** across the full configured interval (with local 16×9 perceptual diff deduplication so static coding saves API quota) + up to **10s of desktop audio**.
- **Native Windows WASAPI Audio Engine (`Services/AudioCaptureService.cs`):**
  - Pure C# COM interop (`IMMDeviceEnumerator`, `IAudioClient`, `IAudioCaptureClient`) capturing **Desktop System Audio** (`AUDCLNT_STREAMFLAGS_LOOPBACK`) into a 10-second `16 kHz` mono PCM ring buffer (~320 KB RAM) plus on-demand **Microphone Voice Chat (`Alt + V`)**.
  - Local **RMS silence detection** skips uploading silent clips automatically.
- **3-Layer Autonomous Self-Learning (`Services/SelfLearningService.cs`):**
  1. Zero-token ambient habit tracking (frequently used apps & night-owl hours).
  2. Implicit engagement feedback (adapts chattiness per app based on whether you engage with Peek Toasts).
  3. Silent background self-reflection every 12 turns into a deduplicated Memory Journal.
- **Privacy Shield & Gaming Ghost Mode:**
  - Automatically blocks screen/audio capture on sensitive windows (Incognito/Private browsing, password managers, `.env`, banking, Discord/Zoom/Teams/Meet calls).
  - **`Alt + G`** activates native Win32 `WS_EX_TRANSPARENT` click-through Ghost Mode so fast bullet-hell or rhythm games never miss a click.
- **Resilient API Client (`Services/GeminiVisionService.cs`):** Automatic `503`/`429` retry with backoff, dynamic live model discovery (`Fetch Live Models`), and automatic fallback chain.

---

## Global Hotkeys

| Hotkey | Action |
| :--- | :--- |
| **`Alt + M`** | Slide out sidebar & read last ~8s screen clip + desktop audio |
| **`Alt + V`** | Toggle microphone recording to talk directly to M'aid |
| **`Alt + G`** | Toggle native Win32 click-through **Gaming Ghost Mode** |
| **`Esc`** | Tuck sidebar back to the `30px` edge handle |

---

## Quick Start (Windows 10/11 + .NET 9 SDK)

```powershell
# Run directly
dotnet run

# Or build Release executable (or double-click LaunchMaid.bat)
dotnet build -c Release
.\bin\Release\net9.0-windows\MaidDesktop.exe
```

On first launch, click **`🧠 Mind` → `👁 API & Vision`** and paste your free Google AI Studio API key (`https://aistudio.google.com/apikey`). Your API key and memories are stored locally only in `%LocalAppData%\MaidDesktop\state.json` and are never committed to Git.
