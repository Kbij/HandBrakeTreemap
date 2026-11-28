@echo off
rem Dubbelklik dit bestand om te bouwen. Het venster blijft altijd open, ook bij fouten
rem (ook als PowerShell het script niet eens kan starten: execution policy, parse-fout, ...).
rem Parameters worden doorgegeven, bv.:  build.cmd -Dev -Run
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -NoPause %*
set "rc=%errorlevel%"
echo.
if not "%rc%"=="0" echo Build mislukt (exitcode %rc%).
pause
exit /b %rc%
