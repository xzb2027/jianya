@echo off
rem 简压原生桥构建脚本（在 "x64 Native Tools Command Prompt for VS 2022" 中运行）
rem 产物：..\artifacts\JianYa.Native.dll
setlocal

if not defined VSCMD_VER (
    echo 请在 "x64 Native Tools Command Prompt for VS 2022" 中运行本脚本。
    exit /b 1
)

set ROOT=%~dp0..
if not exist "%ROOT%\artifacts" mkdir "%ROOT%\artifacts"

cl /nologo /std:c++17 /O2 /utf-8 /EHsc /W4 /LD /DUNICODE /D_UNICODE ^
   /I"%~dp0include" ^
   "%~dp0src\bridge.cpp" ^
   /Fe:"%ROOT%\artifacts\JianYa.Native.dll" ^
   /Fo:"%ROOT%\artifacts\JianYa.Native.obj" ^
   /link /NOLOGO

if errorlevel 1 (
    echo 构建失败。
    exit /b 1
)
echo 已生成 %ROOT%\artifacts\JianYa.Native.dll
endlocal