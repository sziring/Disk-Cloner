@echo off
rem Builds DiskCloner.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set REFS=/r:System.dll /r:System.Core.dll /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /win32manifest:"%~dp0src\app.manifest" %REFS% /out:"%~dp0DiskCloner.exe" "%~dp0src\*.cs"
if errorlevel 1 exit /b 1
if "%1"=="test" "%CSC%" /nologo /target:exe /platform:x64 /define:TESTBUILD %REFS% /out:"%~dp0DiskClonerTest.exe" "%~dp0src\*.cs"
