@echo off
setlocal
set "ROOT=%~dp0"
set "DOTNET=dotnet.exe"
if exist "%ProgramFiles%\dotnet\dotnet.exe" set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
echo Checking the selected-window capture on this desktop. No RGB writes.
"%DOTNET%" "%ROOT%app\DesktopAmbient.dll" --window-capture-test
set "RESULT=%ERRORLEVEL%"
if "%RESULT%"=="0" (
  echo PASS: the capture excluded the separate overlay and handled the window lifecycle.
) else (
  echo Window capture check did not pass. Run it from a signed-in, unlocked desktop.
)
echo Report: "%ROOT%verification\window-capture-test.json"
if /i not "%~1"=="--no-pause" pause
exit /b %RESULT%
