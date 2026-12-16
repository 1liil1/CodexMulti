@echo off
setlocal
if exist "%~dp0app\CodexMulti.exe" (
    "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1" -PublishedApp "%~dp0app"
) else (
    "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1"
)
if errorlevel 1 (
    pause
    exit /b 1
)
