@echo off
rem ZT-Setup: connect this PC to the Zero Tolerance project (see ZT/design-setup.md). Double-click to run.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0ZT-Setup.ps1" %*
echo.
pause
