@echo off
rem Builds the DLL and bin\mirror_test.exe, which checks it outside the game. Needs Visual Studio with C++, and a graphics card to run.
setlocal
cd /d "%~dp0"
if not defined VSCMD_VER for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%i\VC\Auxiliary\Build\vcvars64.bat" >nul
call ..\..\native\build.cmd || exit /b 1
if not exist obj mkdir obj
if not exist bin mkdir bin
copy /y ..\..\native\bin\CRC3D_Mirrors.dll bin >nul || exit /b 1
cl /nologo /std:c++20 /O2 /W4 /EHsc /MT mirror_test.cpp /Fo:obj\ /Fe:bin\mirror_test.exe /link /INCREMENTAL:NO d3d11.lib d3dcompiler.lib || exit /b 1
