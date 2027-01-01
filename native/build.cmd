@echo off
rem Builds bin\CRC3D_Mirrors.dll. Needs Visual Studio with C++.
setlocal
cd /d "%~dp0"
if not defined VSCMD_VER for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%i\VC\Auxiliary\Build\vcvars64.bat" >nul
if not exist obj mkdir obj
if not exist bin mkdir bin
cl /nologo /std:c++20 /O2 /W4 /WX /EHsc /MT /LD /DNOMINMAX /DWIN32_LEAN_AND_MEAN /DNOGDI mirror.cpp /Fo:obj\ /Fe:bin\CRC3D_Mirrors.dll /link /INCREMENTAL:NO /IMPLIB:obj\mirrors.lib || exit /b 1
