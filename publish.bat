@echo off
rem Publishes Hoshi to GitHub by running scripts\publish.ps1. Double-click to run.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\publish.ps1" %*
if errorlevel 1 (echo. & echo Publishing stopped. See the error above.) else (echo. & echo Publishing finished.)
pause
