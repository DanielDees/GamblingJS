@echo off
rem Build and run GamblingSim. %~dp0 = this script's folder, so it works
rem from any working directory (double-click, terminal, shortcut).
dotnet run --project "%~dp0src\GamblingSim\GamblingSim.csproj" -c Release
