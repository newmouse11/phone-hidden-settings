@echo off
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /win32manifest:app.manifest /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /out:PhoneTool.exe PhoneTool.cs
