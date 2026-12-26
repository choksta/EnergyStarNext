@echo off
rem Double-click installer wrapper for EnergyStar Next
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
