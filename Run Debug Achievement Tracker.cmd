@echo off
setlocal
cd /d "%~dp0"
title Achievement Tracker - Debug Launcher

echo Building and launching the latest debug version of Achievement Tracker...
dotnet run --project src\AchievementTracker.App

if errorlevel 1 (
    echo.
    echo The debug build failed. Leave this window open so the error can be inspected.
    pause
)
