@echo off
cd /d "%~dp0"
if exist dist\AjdinOptimizer\ajdinopt.exe (
  dist\AjdinOptimizer\ajdinopt.exe selftest
) else (
  dotnet run --project src\AjdinOptimizer.Cli -c Release -- selftest
)
pause
