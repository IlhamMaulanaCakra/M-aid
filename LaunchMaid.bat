@echo off
setlocal
cd /d "%~dp0"

if not exist "bin\Release\net9.0-windows\MaidDesktop.exe" (
    echo Building M'aid Desktop (Release)...
    dotnet build -c Release
    if errorlevel 1 (
        echo Build failed. Make sure .NET 9 SDK is installed and M'aid is not currently running.
        pause
        exit /b 1
    )
)

start "" "bin\Release\net9.0-windows\MaidDesktop.exe"
