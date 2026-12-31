:: SPDX-License-Identifier: LGPL-3.0-or-later
@echo off
rem Builds the player on its own (PfMusic.Player) into source\out-player: the same sources as
rem build.cmd builds, with the .NET runtime inside the folder. The folder is copied to another
rem computer as it is; nothing has to be installed there.
cd /d "%~dp0.."
dotnet publish source\PfMusic.Player\PfMusic.Player.csproj -c Release -o source\out-player
if errorlevel 1 goto failed
echo Done: source\out-player holds PfMusic.Player.exe and all it needs. Copy that whole folder.
pause
exit /b 0
:failed
echo.
echo The build failed. A running PfMusic.Player.exe keeps its files: quit it from its tray icon, then try again.
pause
exit /b 1
