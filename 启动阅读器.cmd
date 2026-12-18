@echo off
setlocal
cd /d "%~dp0"

set "EXE=bin\Release\net10.0-windows\TickerReader.exe"
if exist "%EXE%" (
  start "" "%EXE%"
  exit /b
)

echo 首次运行，正在构建...
dotnet build "%~dp0TickerReader.csproj" -c Release -v minimal
if errorlevel 1 (
  echo 构建失败，请检查是否安装了 .NET 10 SDK。
  pause
  exit /b 1
)
start "" "%EXE%"
