@echo off
cd /d "%~dp0"
rem 发布（自包含单文件 + VLC 运行库）
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\publish.ps1"
