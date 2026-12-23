@echo off
setlocal
cd /d "%~dp0"

rem Uses the C# compiler that ships with Windows (.NET Framework 4.x). Nothing to install.
rem "pause" is skipped when the CI variable is set (GitHub Actions), so automated builds do not wait for a key.
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo [ERROR] C# compiler not found: %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
  if not defined CI pause
  exit /b 1
)

set "ICON="
if exist "app.ico" set "ICON=/win32icon:app.ico"

"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 %ICON% /out:ShutdownWidget.exe ^
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ShutdownWidget.cs
if errorlevel 1 (
  echo.
  echo [ERROR] Build failed. See the messages above.
  if not defined CI pause
  exit /b 1
)

echo.
echo [OK] Built: %~dp0ShutdownWidget.exe
echo      Double-click ShutdownWidget.exe to start the widget.
echo.
if not defined CI pause
