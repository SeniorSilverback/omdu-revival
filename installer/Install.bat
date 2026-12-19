@echo off
rem Installs OMDU Revival into your Orcs Must Die! Unchained (Steam) folder. Undo with Uninstall.bat.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\install.ps1" %*
echo.
pause
