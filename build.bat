@echo off
setlocal
cd /d "%~dp0"
title Ajdin GTA Optimizer - build

where dotnet >nul 2>nul
if errorlevel 1 (
  echo [GRESKA] Treba .NET 8 SDK ili noviji: https://dotnet.microsoft.com/download
  pause
  exit /b 1
)

if not exist tools\texconv.exe (
  echo texconv.exe nije u tools folderu - pokusavam skinuti...
  call get_texconv.bat
)

echo.
echo === Build (Release) ===
dotnet build AjdinOptimizer.sln -c Release
if errorlevel 1 goto fail

echo.
echo === Publish u dist\AjdinOptimizer ===
dotnet publish src\AjdinOptimizer.App\AjdinOptimizer.App.csproj -c Release -o dist\AjdinOptimizer
if errorlevel 1 goto fail
dotnet publish src\AjdinOptimizer.Cli\AjdinOptimizer.Cli.csproj -c Release -o dist\AjdinOptimizer
if errorlevel 1 goto fail

echo.
echo === Self-test ===
dist\AjdinOptimizer\ajdinopt.exe selftest
echo.
echo Gotovo. Aplikacija: dist\AjdinOptimizer\AjdinOptimizer.exe
echo CLI:        dist\AjdinOptimizer\ajdinopt.exe
pause
exit /b 0

:fail
echo.
echo [GRESKA] Build nije uspio - posalji mi ispis iznad.
pause
exit /b 1
