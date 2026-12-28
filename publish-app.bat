@echo off
rem My Dynamic Island - one-step publish (issue #7).
rem Self-contained single-file exe via the csproj flags.
cd /d "%~dp0"
dotnet publish MyDynamicIsland.csproj -c Release
if errorlevel 1 (echo Publish FAILED & exit /b 1)
echo Done: bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\MyDynamicIsland.exe
