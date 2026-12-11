@echo off
setlocal
set "BOOKABOUT_DATA_ROOT=%~dp0data"
if not defined BOOKABOUT_OPENAI_KEY_FILE if exist "%~dp0key.txt" set "BOOKABOUT_OPENAI_KEY_FILE=%~dp0key.txt"
set "BOOKABOUT_EXE=%~dp0app\fragment-workspace\BookForm.exe"
if /I "%~1"=="--built" goto launch
if not exist "%~dp0.git" if exist "%BOOKABOUT_EXE%" goto launch
call "%~dp0BuildAndRun.cmd" --build-only
if errorlevel 1 exit /b 1
:launch
if not exist "%BOOKABOUT_EXE%" exit /b 1
start "" "%BOOKABOUT_EXE%"
endlocal
