# M'aid Desktop — Native Windows C# / WPF On-Screen AI Companion

An ultra-lightweight, standalone **native Windows desktop overlay companion** built with **C# / WPF (.NET 9)** and **zero external NuGet dependencies**. M'aid sits right on your screen with a floating Visual Novel speech bubble, watches active windows locally (0 API tokens), reads your screen on demand with **Gemini Vision**, and switches to **Win32 Click-Through Ghost Mode** while you game.

## Features
- **Game Booster Slide-Out Sidebar + Auto-Hide:** Tucks into a slim `30px` edge handle (Left or Right screen edge), auto-hides when clicking back into your game/editor, and shows compact Peek Toasts when collapsed.
- **Multimodal Vision + Native Windows WASAPI Audio (`Alt + M` & Timely ~30s Glances):**
  - **Screen Vision:** Captures a downscaled JPEG (~45–70 KB) with a local 16×9 perceptual diff guard to skip frozen screens.
  - **Desktop Audio Hearing (`🎧`):** Zero-dependency Win32 COM WASAPI Loopback 6-second rolling ring buffer (~192 KB RAM) with local RMS silence-skip so M'aid hears your music, rhythm games, and streams alongside your screen.
  - **Voice Mic Chat (`Alt + V` or `🎙`):** Native WASAPI microphone capture—speak out loud and Gemini hears both your words and tone.
- **Zero-Token Active-Window Watcher & 3-Layer Self-Learning:** Quietly observes app habits, adapts chattiness from implicit engagement, and runs silent background self-reflection every 12 turns into `%LocalAppData%\MaidDesktop\state.json`.
- **Privacy Shield:** Automatically blocks screen & audio capture on Incognito/Private browsing, password managers, `.env`, banking, and voice calls (Discord/Zoom/Teams/Meet).
- **Gaming Ghost Mode (`Alt + G`):** Native Win32 `WS_EX_TRANSPARENT` click-through mode so fast bullet-hell or rhythm games never lose a mouse click.

## Run
```powershell
cd "C:\Users\MyBook Z Series\.gemini\antigravity\scratch\maid-desktop"
dotnet run
```
Or build the standalone `.exe`:
```powershell
dotnet build -c Release
# Launches bin\Release\net9.0-windows\MaidDesktop.exe
```
