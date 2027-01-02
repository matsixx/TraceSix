@rem TraceSix - global illumination for Single Player Tarkov
@rem Copyright (C) 2026 matsix
@rem Licensed under the GNU General Public License version 3, WITHOUT ANY WARRANTY. See LICENSE.txt.

@echo off
REM Builds TraceSixRT.dll (TraceSix's hardware ray tracing: a D3D12 device beside the game's D3D11 one) with MSVC:
REM   build.bat         both versions: build\SPT41\TraceSixRT.dll and build\SPT50\TraceSixRT.dll
REM   build.bat SPT41   that one only
REM Nothing is copied into a game (it goes in BepInEx\plugins\TraceSix\native). The trace shader's source lives in the Unity
REM project (shader sources never sit in a mod's folder): dxc compiles it from there into build\GISixRTTrace.h first.
setlocal

set SCRIPT_DIR=%~dp0
set VCVARS="C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
set DXC="C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\dxc.exe"
set HLSL="F:\Unity Game Project\tarkov stuff\Assets\Volumetric clouds\GISixRT\GISixRTTrace.hlsl"
set WIND="F:\Unity Game Project\tarkov stuff\Assets\Volumetric clouds\GISixRT\GISixRTWind.hlsl"
set VERSIONS=SPT41 SPT50
if not "%~1"=="" set VERSIONS=%~1

if not exist %VCVARS% ( echo [build] vcvars64.bat not found: adjust VCVARS. & exit /b 1 )
if not exist %DXC% ( echo [build] dxc.exe not found: adjust DXC. & exit /b 1 )

pushd "%SCRIPT_DIR%"
if not exist build mkdir build

echo [build] compiling the trace shader ...
%DXC% -nologo -T cs_6_5 -E CSMain -O3 -Fh build\GISixRTTrace.h -Vn g_GISixRTTrace %HLSL%
if errorlevel 1 ( popd & echo [build] shader FAILED & exit /b 1 )
%DXC% -nologo -T cs_6_5 -E CSAo -O3 -Fh build\GISixRTAo.h -Vn g_GISixRTAo %HLSL%
if errorlevel 1 ( popd & echo [build] AO shader FAILED & exit /b 1 )
%DXC% -nologo -T cs_6_5 -E CSRefl -O3 -Fh build\GISixRTRefl.h -Vn g_GISixRTRefl %HLSL%
if errorlevel 1 ( popd & echo [build] reflection shader FAILED & exit /b 1 )
%DXC% -nologo -T cs_6_5 -E CSCells -O3 -Fh build\GISixRTCells.h -Vn g_GISixRTCells %HLSL%
if errorlevel 1 ( popd & echo [build] light cells shader FAILED & exit /b 1 )
%DXC% -nologo -T cs_6_5 -E CSPanel -O3 -Fh build\GISixRTPanel.h -Vn g_GISixRTPanel %HLSL%
if errorlevel 1 ( popd & echo [build] panel shadow shader FAILED & exit /b 1 )
%DXC% -nologo -T cs_6_5 -E CSSun -O3 -Fh build\GISixRTSun.h -Vn g_GISixRTSun %HLSL%
if errorlevel 1 ( popd & echo [build] sun shader FAILED & exit /b 1 )
%DXC% -nologo -T cs_6_5 -E CSSunMap -O3 -Fh build\GISixRTSunMap.h -Vn g_GISixRTSunMap %HLSL%
if errorlevel 1 ( popd & echo [build] fog sun map shader FAILED & exit /b 1 )
%DXC% -nologo -T cs_6_5 -E CSWind -O3 -Fh build\GISixRTWind.h -Vn g_GISixRTWind %WIND%
if errorlevel 1 ( popd & echo [build] tree wind shader FAILED & exit /b 1 )

call %VCVARS% >nul
if errorlevel 1 ( popd & echo [build] failed to init MSVC env. & exit /b 1 )

for %%V in (%VERSIONS%) do (
  call :compile %%V
  if errorlevel 1 ( popd & echo [build] %%V FAILED & exit /b 1 )
)
popd
endlocal
exit /b 0

:compile
echo [build] compiling GISixRT.cpp for %1 ...
if not exist build\%1 mkdir build\%1
REM /MT = static CRT so the DLL needs no VC++ redist on the user's machine.
cl /nologo /LD /O2 /EHsc /MT /std:c++17 /DNDEBUG /D%1 /W3 ^
   /Fo"build\%1\\" /Fe"build\%1\TraceSixRT.dll" ^
   GISixRT.cpp ^
   /link d3d11.lib d3d12.lib dxgi.lib dxguid.lib ^
   /IMPLIB:"build\%1\TraceSixRT.lib"
if errorlevel 1 exit /b 1
echo [build] OK -^> %SCRIPT_DIR%build\%1\TraceSixRT.dll
exit /b 0
