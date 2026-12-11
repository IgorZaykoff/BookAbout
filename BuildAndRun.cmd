@echo off
rem Build the desktop executable relative to this checkout. The launcher also calls this in build-only mode.

setlocal
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
    echo .NET 10 SDK is required. Install it and run this file again.
    pause
    exit /b 1
)
echo Building BookAbout...
dotnet build "%~dp0BookForm.csproj" --configuration Release --output "%~dp0app\fragment-workspace" --nologo
if errorlevel 1 (
    echo Build failed. The application was not started.
    pause
    exit /b 1
)
if /I "%~1"=="--build-only" exit /b 0
call "%~dp0Start-BookAbout.cmd" --built
endlocal
