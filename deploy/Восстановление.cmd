@echo off
rem MyBackup: restore data from the backup on THIS computer, without installing anything.
rem Double-click this file in the unpacked MyBackup folder.
chcp 65001 >nul
cd /d "%~dp0"
rem Files from a downloaded zip are marked "from the internet": unmark them so Windows does not block MyBackup.exe.
set "MYBACKUP_DIR=%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-ChildItem -LiteralPath $env:MYBACKUP_DIR | Unblock-File" >nul 2>&1
"%~dp0MyBackup.exe" restore %*
echo.
pause
