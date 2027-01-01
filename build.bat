@echo off
REM ============================================================
REM  OpenFences build script
REM  Usage:
REM    build.bat            Debug build (default)
REM    build.bat release    Release build
REM    build.bat publish    AOT single-file exe (win-x64),
REM                         requires MSVC linker from VS Build Tools
REM ============================================================
setlocal
cd /d "%~dp0"

set PROJECT=src\OpenFences\OpenFences.csproj

if /i "%~1"=="" goto do_build
if /i "%~1"=="release" goto do_release
if /i "%~1"=="publish" goto do_publish
echo Unknown argument: %~1
echo Usage: build.bat [release^|publish]
exit /b 2

:do_build
echo [build] Debug build...
dotnet build "%PROJECT%" -c Debug
goto result

:do_release
echo [build] Release build...
dotnet build "%PROJECT%" -c Release
goto result

:do_publish
echo [publish] Restoring packages...
dotnet restore "%PROJECT%"
if errorlevel 1 goto fail
echo [publish] Publishing AOT single-file exe (win-x64)...
set "NATIVE_ARG="
call :setup_native
if defined NATIVE_TOOLS set "NATIVE_ARG=-p:IlcUseEnvironmentalTools=true"
dotnet publish "%PROJECT%" -c Release -r win-x64 --self-contained -o publish %NATIVE_ARG%
if errorlevel 1 goto fail
echo.
echo Build succeeded. Output: %CD%\publish\OpenFences.exe
exit /b 0

REM Locate MSVC and the Windows SDK directly (without vcvarsall/vswhere inside MSBuild).
REM This works even when Visual Studio's registry-based SDK detection is unavailable.
:setup_native
set "NATIVE_TOOLS="
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" exit /b 1
set "VSPATH="
for /f "usebackq delims=" %%P in (`"%VSWHERE%" -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2^>nul`) do set "VSPATH=%%P"
if not defined VSPATH exit /b 1
set "MSVC_VER="
if exist "%VSPATH%\VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt" set /p MSVC_VER=<"%VSPATH%\VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt"
if not defined MSVC_VER for /f "delims=" %%V in ('dir /b /ad /o-n "%VSPATH%\VC\Tools\MSVC" 2^>nul') do if not defined MSVC_VER set "MSVC_VER=%%V"
if not defined MSVC_VER exit /b 1
set "MSVC=%VSPATH%\VC\Tools\MSVC\%MSVC_VER%"
if not exist "%MSVC%\bin\Hostx64\x64\link.exe" exit /b 1
set "SDK_ROOT=%ProgramFiles(x86)%\Windows Kits\10"
set "SDK_VER="
for /f "delims=" %%V in ('dir /b /ad /o-n "%SDK_ROOT%\Lib" 2^>nul') do if not defined SDK_VER if exist "%SDK_ROOT%\Lib\%%V\um\x64\kernel32.lib" set "SDK_VER=%%V"
if not defined SDK_VER exit /b 1
set "PATH=%MSVC%\bin\Hostx64\x64;%PATH%"
set "LIB=%MSVC%\lib\x64;%MSVC%\ATLMFC\lib\x64;%SDK_ROOT%\Lib\%SDK_VER%\um\x64;%SDK_ROOT%\Lib\%SDK_VER%\ucrt\x64;%LIB%"
set "INCLUDE=%MSVC%\include;%MSVC%\ATLMFC\include;%SDK_ROOT%\Include\%SDK_VER%\um;%SDK_ROOT%\Include\%SDK_VER%\ucrt;%SDK_ROOT%\Include\%SDK_VER%\shared;%INCLUDE%"
set "NATIVE_TOOLS=1"
exit /b 0

:result
if errorlevel 1 goto fail
echo.
echo Build succeeded.
exit /b 0

:fail
echo.
echo Build FAILED. Please check the errors above.
exit /b 1
