@echo off
setlocal
cd /d "%~dp0"
title SecurityWin - compilando

dotnet --list-sdks 2>nul | findstr /r "[0-9]" >nul
if errorlevel 1 (
  echo.
  echo  O .NET SDK nao esta instalado.
  echo  Abra o Terminal e rode:
  echo.
  echo      winget install Microsoft.DotNet.SDK.10
  echo.
  echo  Depois feche e abra este arquivo de novo.
  echo.
  pause
  exit /b 1
)

taskkill /im SecurityWin.exe /f >nul 2>&1

echo Compilando o SecurityWin...
dotnet publish "src\SecurityWin.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o "dist"
if errorlevel 1 (
  echo.
  echo  A compilacao falhou. Copie a mensagem de erro acima e me mande.
  pause
  exit /b 1
)

echo.
echo  Pronto! O programa esta em: %~dp0dist\SecurityWin.exe
echo  Abrindo agora...
start "" "%~dp0dist\SecurityWin.exe"
timeout /t 4 >nul
