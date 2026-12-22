# M'aid Desktop — Native Windows C# / WPF On-Screen AI Companion

An ultra-lightweight, standalone **native Windows desktop overlay companion** built with **C# / WPF (.NET 9)** and **zero external NuGet dependencies**. M'aid sits right on your screen with a floating Visual Novel speech bubble, watches active windows locally (0 API tokens), reads your screen on demand with **Gemini Vision**, and switches to **Win32 Click-Through Ghost Mode** while you game.

## Features
- **Frameless Transparent Desktop Sprite:** Draggable anywhere on your monitor, always-on-top, subtle breathing animation, and 6 expression sprites (`idle`, `happy`, `teasing`, `strict`, `thinking`, `sleepy`).
- **On-Demand Screen Reading (`Alt + M` or `👁 Look`):** Captures a downscaled JPEG (~50–80 KB) and sends it to **Google AI Studio (`gemini-3.5-flash-lite`)** with 503/429 retry + automatic fallback chain.
- **Zero-Token Active-Window Watcher:** Uses Win32 `GetForegroundWindow` + `GetWindowText` locally to react when you code (`VS Code`, `Unity`, `Godot`), game (`Touhou`, `Danmaku`, `Melatonin`), or get distracted (`YouTube`, `Reddit`) during a focus sprint—using **0 API tokens**.
- **Privacy Shield:** Automatically blocks screen capture when the active window looks sensitive (Incognito/Private browsing, password managers, `.env`, banking).
- **Gaming Ghost Mode (`Alt + G`):** Native Win32 `WS_EX_TRANSPARENT` click-through + dimmed opacity so fast bullet-hell or rhythm games never lose a mouse click.
- **Standalone Offline-First Brain:** Stores Bond Levels, Personality Dials (Playfulness / Strictness / Warmth), Categorized Memory Journal, 3 Flagship Projects, and Idea Parking Lot in `%LocalAppData%\MaidDesktop\state.json`.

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
