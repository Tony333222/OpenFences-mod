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
dotnet publish "%PROJECT%" -c Release -r win-x64 --self-contained -o publish
if errorlevel 1 goto fail
echo.
echo Build succeeded. Output: %CD%\publish\OpenFences.exe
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
