@echo off
rem Builds bin\CRC3D_Culling.dll, and bin\test.exe bin\views_test.exe and bin\mirror_test.exe with the argument "test". Needs Visual Studio with C++.
setlocal
cd /d "%~dp0"
if not defined VSCMD_VER for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%i\VC\Auxiliary\Build\vcvars64.bat" >nul
if not exist obj mkdir obj
if not exist bin mkdir bin
fxc /nologo /WX /O3 /T cs_5_0 /D REDUCE_DEPTH=1 /Vn g_reduce_depth /Fh obj\reduce_depth.h culling.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /D REDUCE_LEVEL=1 /Vn g_reduce_level /Fh obj\reduce_level.h culling.hlsl >nul || exit /b 1
for %%i in (1 2 4 8) do fxc /nologo /WX /O3 /T cs_5_0 /D REDUCE_DEPTH=1 /D MARKED=%%i /Vn g_reduce_marked%%i /Fh obj\reduce_marked%%i.h culling.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /D TEST_VIEW=1 /Vn g_test_view /Fh obj\test_view.h culling.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /D TEST_VIEW=1 /D TEST_PARTS=1 /Vn g_test_parts /Fh obj\test_parts.h culling.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /Vn g_test_boxes /Fh obj\test_boxes.h culling.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T vs_5_0 /D MIRROR_VERTEX=1 /Vn g_mirror_vertex /Fh obj\mirror_vertex.h mirror.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T ps_5_0 /Vn g_mirror_pixel /Fh obj\mirror_pixel.h mirror.hlsl >nul || exit /b 1
fxc /nologo /WX /O3 /T ps_5_0 /D MIRROR_SURFACE=1 /Vn g_mirror_surface /Fh obj\mirror_surface.h mirror.hlsl >nul || exit /b 1
cl /nologo /std:c++20 /O2 /W4 /WX /EHsc /MT /LD /I obj culling.cpp clusters.cpp mirror.cpp /Fo:obj\ /Fe:bin\CRC3D_Culling.dll /link /INCREMENTAL:NO /IMPLIB:obj\culling.lib || exit /b 1
if "%1"=="test" (cl /nologo /std:c++20 /O2 /W4 /EHsc /MT test.cpp /Fo:obj\ /Fe:bin\test.exe /link /INCREMENTAL:NO d3d11.lib || exit /b 1)
if "%1"=="test" (cl /nologo /std:c++20 /O2 /W4 /EHsc /MT views_test.cpp /Fo:obj\ /Fe:bin\views_test.exe /link /INCREMENTAL:NO d3d11.lib d3dcompiler.lib || exit /b 1)
if "%1"=="test" (cl /nologo /std:c++20 /O2 /W4 /EHsc /MT mirror_test.cpp /Fo:obj\ /Fe:bin\mirror_test.exe /link /INCREMENTAL:NO d3d11.lib d3dcompiler.lib || exit /b 1)
