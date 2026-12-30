@echo off
rem Uses the C# compiler that ships with Windows (.NET Framework 4.x); no SDK needed.
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%FW%\csc.exe" /nologo /optimize /target:winexe /platform:x64 /lib:"%FW%\WPF" /r:PresentationCore.dll /r:PresentationFramework.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:NetHud.exe src\Program.cs || exit /b 1
start /wait "" NetHud.exe --selftest
if errorlevel 1 (echo Self-test failed at check %errorlevel% & exit /b 1)
echo Built NetHud.exe, self-test passed
