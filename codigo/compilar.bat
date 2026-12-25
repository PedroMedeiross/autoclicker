@echo off
rem Gera o AutoClicker.exe usando o compilador que ja vem no Windows.
setlocal
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%FW%\csc.exe" /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /out:"..\AutoClicker.exe" ^
 /win32manifest:app.manifest /win32icon:icone.ico /resource:MainWindow.xaml,MainWindow.xaml ^
 /lib:"%FW%\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:"%FW%\System.Xaml.dll" ^
 Native.cs Engine.cs App.cs
exit /b %ERRORLEVEL%
