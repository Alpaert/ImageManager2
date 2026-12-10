@echo off
chcp 65001 >nul
title ImageManager2 Sandbox Manager
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Sandbox-Manager.ps1" %*
set EXIT_CODE=%ERRORLEVEL%
if not "%EXIT_CODE%"=="0" (
    echo.
    echo [ExitCode=%EXIT_CODE%] Press any key to close...
    pause >nul
)
exit /b %EXIT_CODE%
