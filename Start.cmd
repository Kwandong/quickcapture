@echo off
setlocal
set "capture_csc=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%capture_csc%" set "capture_csc=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%capture_csc%" (
  echo Microsoft .NET Framework 4.x compiler was not found.
  pause
  exit /b 1
)
for %%I in ("%capture_csc%") do set "capture_framework=%%~dpI"
"%capture_csc%" /nologo /target:winexe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:Microsoft.CSharp.dll /r:"%capture_framework%WPF\UIAutomationClient.dll" /r:"%capture_framework%WPF\UIAutomationTypes.dll" /r:"%capture_framework%WPF\WindowsBase.dll" /win32icon:"%~dp0QuickCapture.ico" /resource:"%~dp0QuickCapture.ico",QuickCapture.ico /out:"%~dp0QuickCapture.exe" "%~dp0QuickCapture.cs" "%~dp0DoubleClickPaste.cs"
if errorlevel 1 (
  echo If QuickCapture is already running, exit it from its tray menu and try again.
  pause
  exit /b 1
)
start "" "%~dp0QuickCapture.exe"
