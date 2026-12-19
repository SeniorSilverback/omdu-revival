@echo off
rem Starts only the OMDU server (for example when you start the game yourself).
title OMDU Dashboard Server
cd /d "%~dp0server"
dotnet OMDUServer.dll
echo.
echo The server has stopped. Press any key to close this window.
pause >nul
