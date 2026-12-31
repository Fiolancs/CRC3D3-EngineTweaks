@echo off
rem Builds bin\CRC3D_Mirrors.dll. Needs Visual Studio with C++.
setlocal
cd /d "%~dp0"
if not defined VSCMD_VER for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%i\VC\Auxiliary\Build\vcvars64.bat" >nul
if not exist obj mkdir obj
if not exist bin mkdir bin
fxc /nologo /WX /O3 /T vs_5_0 /D MIRROR_VERTEX=1 /Vn g_mirror_vertex /Fh obj\mirror_vertex.h mirror.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T vs_5_0 /D MIRROR_VERTEX=1 /D FAR_PLANE=1 /Vn g_mirror_far_vertex /Fh obj\mirror_far_vertex.h mirror.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T ps_5_0 /Vn g_mirror_pixel /Fh obj\mirror_pixel.h mirror.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T ps_5_0 /D MIRROR_SURFACE=1 /Vn g_mirror_surface /Fh obj\mirror_surface.h mirror.hlsl >nul || exit /b 1
cl /nologo /std:c++20 /O2 /W4 /WX /EHsc /MT /LD /DNOMINMAX /DWIN32_LEAN_AND_MEAN /DNOGDI /I obj mirror.cpp /Fo:obj\ /Fe:bin\CRC3D_Mirrors.dll /link /INCREMENTAL:NO /IMPLIB:obj\mirrors.lib || exit /b 1
