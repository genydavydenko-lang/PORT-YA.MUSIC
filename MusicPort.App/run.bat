@echo off
setlocal
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET 8 SDK not found. Install it from https://dotnet.microsoft.com/download/dotnet/8.0
  pause
  exit /b 1
)
dotnet run --project "MusicPort.App.csproj"
if errorlevel 1 (
  echo.
  echo MusicPort failed to start. See the error above.
  pause
)
