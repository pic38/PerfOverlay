@echo off
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /target:winexe /platform:x64 /out:PerfOverlay.exe ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll PerfOverlay.cs FpsSource.cs AmdGpu.cs
if errorlevel 1 (echo. & echo ECHEC de la compilation & pause & exit /b 1)
echo PerfOverlay.exe compile.
