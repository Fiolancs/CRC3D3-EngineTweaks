@echo off
rem Builds bin\CRC3D_Culling.dll, and bin\test.exe with the argument "test". Needs Visual Studio with C++.
setlocal
cd /d "%~dp0"
if not defined VSCMD_VER for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%i\VC\Auxiliary\Build\vcvars64.bat" >nul
if not exist obj mkdir obj
if not exist bin mkdir bin
fxc /nologo /WX /O3 /T cs_5_0 /D REDUCE_DEPTH=1 /Vn g_reduce_depth /Fh obj\reduce_depth.h culling.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /D REDUCE_LEVEL=1 /Vn g_reduce_level /Fh obj\reduce_level.h culling.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /Vn g_test_boxes /Fh obj\test_boxes.h culling.hlsl >nul || exit /b 1
cl /nologo /std:c++20 /O2 /W4 /WX /EHsc /MT /LD /I obj culling.cpp /Fo:obj\ /Fe:bin\CRC3D_Culling.dll /link /INCREMENTAL:NO /IMPLIB:obj\culling.lib || exit /b 1
if "%1"=="test" (cl /nologo /std:c++20 /O2 /W4 /EHsc /MT test.cpp /Fo:obj\ /Fe:bin\test.exe /link /INCREMENTAL:NO d3d11.lib || exit /b 1)
