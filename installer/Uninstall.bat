@echo off
rem Puts the original game files back. Your progress in the server folder is kept.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\uninstall.ps1" %*
echo.
pause
