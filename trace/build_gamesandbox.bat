@echo off
REM Builds gamesandbox.exe (the TRACE engine's sandboxed game/module runner) with MSVC.
REM Build tree outside Dropbox (a CMake cache bakes in absolute paths); results copied to trace\bin\ with wasmtime.dll.
setlocal
set "SRC=%USERPROFILE%\Dropbox\Coding\TERMinator-Windows\trace"
set "BUILDDIR=%USERPROFILE%\TERMinator-Windows-build\gamesandbox"

call "%USERPROFILE%\Dropbox\Coding\BBSGames\Doom\scripts\find_cmake.bat" || exit /b 1

if not exist "%BUILDDIR%\CMakeCache.txt" (
    "%CMAKE%" -S "%SRC%\host" -B "%BUILDDIR%" -G "Visual Studio 17 2022" -A x64
    if errorlevel 1 exit /b 1
)
"%CMAKE%" --build "%BUILDDIR%" --config Release
if errorlevel 1 exit /b 1

if not exist "%SRC%\bin" mkdir "%SRC%\bin"
copy /y "%BUILDDIR%\Release\gamesandbox.exe" "%SRC%\bin\" >nul
if exist "%BUILDDIR%\Release\gamesandbox_probe.exe" copy /y "%BUILDDIR%\Release\gamesandbox_probe.exe" "%SRC%\bin\" >nul
copy /y "%SRC%\third_party\wasmtime-v48.0.2-x86_64-windows-c-api\lib\wasmtime.dll" "%SRC%\bin\" >nul
REM The GPU for modules (gpu.c): wgpu-native is delay-loaded, so this DLL only matters when a module draws on the GPU
if exist "%SRC%\third_party\wgpu-native-v29.0.1.1\lib\wgpu_native.dll" copy /y "%SRC%\third_party\wgpu-native-v29.0.1.1\lib\wgpu_native.dll" "%SRC%\bin\" >nul
REM DXC for D3D12 (gpu.c uses it when it's beside gamesandbox.exe): 16-bit floats in shaders need it
if exist "%SRC%\third_party\dxc-1.8.2502\dxcompiler.dll" copy /y "%SRC%\third_party\dxc-1.8.2502\dxcompiler.dll" "%SRC%\bin\" >nul
if exist "%SRC%\third_party\dxc-1.8.2502\dxil.dll" copy /y "%SRC%\third_party\dxc-1.8.2502\dxil.dll" "%SRC%\bin\" >nul
echo Built trace\bin\gamesandbox.exe
