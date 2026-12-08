@echo off
setlocal
cd /d %~dp0

rem Beast's native code, Windows only: audio\beast_audio.c with miniaudio (public domain or MIT-0).
rem   beast_audio.lib  linked into the Native AOT beast.exe; no DLL ships
rem   beast_audio.dll  for JIT runs (dotnet build, the debugger)
rem Beast.Native.targets runs this when a source is newer than the outputs; there is no need to run it by hand.
rem Outputs go to the repo's build\bin\native\win-x64\<configuration>\ (git-ignored).
rem Usage: build-native.bat Debug^|Release

set CONFIG=%~1
if "%CONFIG%"=="Debug" (
	set OPT=/Od /Z7
	set LINKOPT=/DEBUG
) else if "%CONFIG%"=="Release" (
	set OPT=/O2
	set LINKOPT=
) else (
	echo usage: build-native.bat Debug^|Release
	exit /b 1
)

set OUTDIR=..\..\build\bin\native\win-x64\%CONFIG%
set OBJDIR=..\..\build\obj\native\win-x64\%CONFIG%\audio

set VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe
if not exist "%VSWHERE%" (
	echo vswhere.exe not found -- install the Visual Studio C++ Build Tools.
	exit /b 1
)

for /f "usebackq tokens=*" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find VC\Auxiliary\Build\vcvars64.bat`) do set VCVARS=%%i
if not defined VCVARS (
	echo MSVC C++ build tools not found -- install the Visual Studio C++ Build Tools.
	exit /b 1
)

call "%VCVARS%" >nul
if not exist %OUTDIR% mkdir %OUTDIR%
if exist %OBJDIR% rmdir /s /q %OBJDIR%
mkdir %OBJDIR%\static
mkdir %OBJDIR%\dll

rem The static library uses /MT, the CRT ILCompiler links on win-x64.
echo === beast_audio ===
cl /nologo /c %OPT% /MT /W3 /Fo%OBJDIR%\static\ audio\beast_audio.c
if errorlevel 1 exit /b 1
lib /nologo /out:%OUTDIR%\beast_audio.lib %OBJDIR%\static\beast_audio.obj
if errorlevel 1 exit /b 1

cl /nologo /c %OPT% /MT /W3 /DBEAST_AUDIO_DLL /Fo%OBJDIR%\dll\ audio\beast_audio.c
if errorlevel 1 exit /b 1
link /nologo /DLL %LINKOPT% /OUT:%OUTDIR%\beast_audio.dll /IMPLIB:%OBJDIR%\dll\implib.lib %OBJDIR%\dll\beast_audio.obj
if errorlevel 1 exit /b 1

echo Built %OUTDIR%\: beast_audio.lib, beast_audio.dll
