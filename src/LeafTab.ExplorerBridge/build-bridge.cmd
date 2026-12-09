@echo off
setlocal EnableExtensions

set "SRC_DIR=%~dp0"
set "OUT_DIR=%~1"
if "%OUT_DIR%"=="" (
    echo Usage: build-bridge.cmd ^<output-dir^>
    exit /b 1
)

if not exist "%OUT_DIR%" mkdir "%OUT_DIR%"

set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" (
    echo [LeafTab.ExplorerBridge] vswhere.exe not found at "%VSWHERE%".
    exit /b 1
)

set "VS_DIR="
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS_DIR=%%i"
if "%VS_DIR%"=="" (
    echo [LeafTab.ExplorerBridge] Visual Studio C++ x64 build tools not found.
    exit /b 1
)

call "%VS_DIR%\VC\Auxiliary\Build\vcvars64.bat" >nul
if errorlevel 1 (
    echo [LeafTab.ExplorerBridge] Failed to initialize vcvars64.bat.
    exit /b 1
)

cl /nologo /std:c++17 /utf-8 /LD /O2 /MT /W4 /WX /EHsc /guard:cf /DUNICODE /D_UNICODE ^
    "%SRC_DIR%ExplorerBridge.cpp" ^
    /Fo"%OUT_DIR%\ExplorerBridge.obj" ^
    /Fe"%OUT_DIR%\LeafTabExplorerBridge.dll" ^
    /link /DEF:"%SRC_DIR%ExplorerBridge.def" /OPT:REF /OPT:ICF /GUARD:CF /DYNAMICBASE /NXCOMPAT /HIGHENTROPYVA
if errorlevel 1 exit /b 1

exit /b 0
