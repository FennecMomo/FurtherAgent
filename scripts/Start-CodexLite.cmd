@echo off
setlocal
set "FURTHERAGENT_BACKEND=codex-lite"
set "FURTHERAGENT_CODEX_EXECUTABLE=%~2"
if not defined FURTHERAGENT_CODEX_EXECUTABLE for %%I in (codex.exe) do set "FURTHERAGENT_CODEX_EXECUTABLE=%%~$PATH:I"
if not defined FURTHERAGENT_CODEX_EXECUTABLE for /r "%APPDATA%\npm\node_modules\@openai\codex" %%I in (codex.exe) do if exist "%%I" set "FURTHERAGENT_CODEX_EXECUTABLE=%%I"
if not exist "%FURTHERAGENT_CODEX_EXECUTABLE%" (
    echo Install Codex CLI or run Start-CodexLite.cmd --start "path-to-codex.exe".
    goto error
)
if exist "%LOCALAPPDATA%\Microsoft\dotnet\shared\Microsoft.NETCore.App\10.*" (
    set "DOTNET_ROOT=%LOCALAPPDATA%\Microsoft\dotnet"
    set "DOTNET_ROOT_X64=%LOCALAPPDATA%\Microsoft\dotnet"
)
if /i "%~1"=="--probe" goto probe
if exist "%LOCALAPPDATA%\FurtherAgent\Lite\use-desktop-login" goto start
setlocal
set "CODEX_HOME=%LOCALAPPDATA%\FurtherAgent\Lite\codex"
if not exist "%CODEX_HOME%" mkdir "%CODEX_HOME%"
if exist "%CODEX_HOME%\.desktop-login-id" (
    echo The shared login is still linked. Finish disconnecting it before signing in independently.
    goto error
)
"%FURTHERAGENT_CODEX_EXECUTABLE%" login status
if errorlevel 1 (
    echo Sign in to Codex for Lite. Your desktop login will not be modified.
    "%FURTHERAGENT_CODEX_EXECUTABLE%" login
    if errorlevel 1 goto error
)
endlocal
:start
"%~dp0FurtherAgent.Host.exe"
if errorlevel 1 goto error
exit /b 0
:probe
"%~dp0FurtherAgent.Host.exe" --probe
exit /b %errorlevel%
:error
if /i not "%~1"=="--probe" pause
exit /b 1
