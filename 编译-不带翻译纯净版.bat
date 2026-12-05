@echo off
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1 -Variant Lite
if errorlevel 1 exit /b %errorlevel%
