@echo off
rem ============================================================
rem  TuZhuan - double-click build entry (Windows)
rem  This file is only a launcher: all build logic lives in
rem  publish.ps1. It exists so that double-clicking works even
rem  when PowerShell execution policy blocks .ps1 files.
rem
rem  Any extra arguments are forwarded, e.g.:
rem      publish.bat -SkipRuntime
rem ============================================================
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0publish.ps1" %*
set "RC=%ERRORLEVEL%"
echo.
if "%RC%"=="0" (
    echo [OK] build finished - see the publish\ folder
) else (
    echo [FAILED] build failed with exit code %RC%
)
pause
exit /b %RC%
