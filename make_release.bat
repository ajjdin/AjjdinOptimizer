@echo off
setlocal
cd /d "%~dp0"
title Ajdin GTA Optimizer - release paket

where dotnet >nul 2>nul
if errorlevel 1 (
  echo [GRESKA] Treba .NET 8 SDK ili noviji: https://dotnet.microsoft.com/download
  pause
  exit /b 1
)

if not exist tools\texconv.exe call get_texconv.bat
if exist dist\AjdinOptimizer rmdir /s /q dist\AjdinOptimizer

echo === Publish ===
dotnet publish src\AjdinOptimizer.App\AjdinOptimizer.App.csproj -c Release -o dist\AjdinOptimizer
if errorlevel 1 goto fail
dotnet publish src\AjdinOptimizer.Cli\AjdinOptimizer.Cli.csproj -c Release -o dist\AjdinOptimizer
if errorlevel 1 goto fail

echo === Self-test ===
dist\AjdinOptimizer\ajdinopt.exe selftest
if errorlevel 1 goto fail

copy /y README.md dist\AjdinOptimizer\ >nul
copy /y THIRD_PARTY_NOTICES.md dist\AjdinOptimizer\ >nul
copy /y LICENSE dist\AjdinOptimizer\LICENSE.txt >nul
if exist AjdinOptimizer-win-x64.zip del /q AjdinOptimizer-win-x64.zip
powershell -NoProfile -Command "Compress-Archive -Path 'dist\AjdinOptimizer\*' -DestinationPath 'AjdinOptimizer-win-x64.zip' -Force"
if errorlevel 1 goto fail

echo.
echo Gotovo: AjdinOptimizer-win-x64.zip
echo Njega prevuci na GitHub Release (Attach binaries).
pause
exit /b 0

:fail
echo.
echo [GRESKA] Nije uspjelo - posalji mi ispis iznad.
pause
exit /b 1
