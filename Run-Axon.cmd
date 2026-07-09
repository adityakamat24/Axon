@echo off
rem ============================================================================
rem  Run-Axon.cmd  —  one-click build-and-launch for Axon.
rem  Double-click this file. It quits any running Axon, builds a fresh Release,
rem  and launches it. No need to type dotnet commands.
rem ============================================================================
setlocal EnableExtensions
cd /d "%~dp0"

echo.
echo  ===  A X O N  ===  build ^& launch
echo.

rem 1) Quit any running instance first. A locked Axon.exe makes the build
rem    silently copy stale DLLs (the "I rebuilt but nothing changed" trap).
echo  [1/3] Stopping any running Axon...
taskkill /IM Axon.exe /F >nul 2>&1
rem give Windows a moment to release the file locks
ping -n 3 127.0.0.1 >nul

rem 2) Build Release. First build downloads packages and takes a couple minutes;
rem    later builds are quick.
echo  [2/3] Building Axon (Release)... first run can take a few minutes.
dotnet build src\Axon.sln -c Release -v quiet --nologo
if errorlevel 1 (
    echo.
    echo  BUILD FAILED — scroll up to see the errors. Nothing was launched.
    echo.
    pause
    exit /b 1
)

rem 3) Launch the fresh build. The solution build writes to bin\x64\Release.
set "EXE=src\Axon.App\bin\x64\Release\net8.0-windows10.0.22000.0\Axon.exe"
if not exist "%EXE%" (
    echo.
    echo  Could not find the freshly built Axon.exe at:
    echo    %EXE%
    echo  The build succeeded but the output path was unexpected — check bin\ .
    echo.
    pause
    exit /b 1
)

echo  [3/3] Launching Axon...
start "" "%EXE%"
echo.
echo  Axon is starting. Give it ~20s, then press  Shift + Ctrl + Space  to talk.
echo  It lives in your system tray (right-click the tray icon for Settings / Quit).
echo  You can close this window now.
echo.
ping -n 5 127.0.0.1 >nul
endlocal
