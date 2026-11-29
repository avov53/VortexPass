@echo off
setlocal
chcp 65001 >nul
pushd "%~dp0"
echo Building Android APK. Logs: android\.toolchain
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0android\scripts\distandroid.ps1"
set "build_result=%ERRORLEVEL%"
if not "%build_result%"=="0" echo Android build failed. Previous APK was not replaced.
popd
pause
exit /b %build_result%
