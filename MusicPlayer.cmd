@echo off
rem The script of a PecoFence script fence: it runs the player next to it and ends with it.
rem PecoFence reads the two tags after "exit /b" from this file (cmd never gets that far):
rem they make the fence a streaming one, called 音乐播放器.
"%~dp0PfMusic.exe" %*
exit /b
<pecofence.type>streamable</pecofence.type>
<pecofence.title>音乐播放器</pecofence.title>
