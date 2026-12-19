@echo off
rem Starts the OMDU server in its own window (unless you joined a friend's server), then
rem Orcs Must Die! Unchained through Steam.
if not exist "%~dp0mode.txt" (
    echo OMDU Revival is not installed yet. Running Install.bat first...
    echo.
    call "%~dp0Install.bat"
    if not exist "%~dp0mode.txt" exit /b 1
)
set /p OMDUMODE=<"%~dp0mode.txt"
if /i not "%OMDUMODE:~0,4%"=="join" (
    start "OMDU Dashboard Server" /d "%~dp0server" cmd /k dotnet OMDUServer.dll
    timeout /t 3 /nobreak >nul
)
start "" steam://rungameid/427270
