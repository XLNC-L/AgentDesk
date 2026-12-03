@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"

net session >nul 2>&1
if %errorlevel%==0 goto elevated

echo.
echo 这个安装程序需要管理员权限（只有这一次）。
echo 屏幕上会弹一个 UAC 确认框，点「是」继续。
echo.
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
exit /b

:elevated
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\setup.ps1"
echo.
pause
