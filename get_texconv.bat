@echo off
cd /d "%~dp0"
if not exist tools mkdir tools
echo Skidam texconv.exe (Microsoft DirectXTex, MIT licenca) sa GitHub-a...
powershell -NoProfile -ExecutionPolicy Bypass -Command "[Net.ServicePointManager]::SecurityProtocol='Tls12'; try { Invoke-WebRequest -Uri 'https://github.com/microsoft/DirectXTex/releases/latest/download/texconv.exe' -OutFile 'tools\texconv.exe' -UseBasicParsing; exit 0 } catch { Write-Host $_; exit 1 }"
if exist tools\texconv.exe (
  echo OK: tools\texconv.exe
) else (
  echo Nije uspjelo. Skini rucno texconv.exe sa https://github.com/microsoft/DirectXTex/releases i stavi ga u tools\
  echo Program radi i bez njega ^(ugradjeni enkoder^), samo BC7 teksture tada ne moze re-enkodirati.
)
