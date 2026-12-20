@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Use the .NET 8 SDK pinned by tools\diffycat\global.json.
pushd "%~dp0tools\diffycat" || exit /b 1
set "STAGE=..\..\obj\diffycat\single"
set "OUT=..\..\dist\diffycat"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo ERROR: Install the .NET 8 SDK to build DIFFYCAT. 1>&2
    goto failed
)

echo Publishing DIFFYCAT for Windows x64 with the installed .NET 8 runtime...
dotnet publish Diffycat.csproj -c Release -r win-x64 --self-contained false ^
    --artifacts-path "..\..\obj\diffycat" --output "%STAGE%" ^
    -p:PublishSingleFile=true -p:DebugType=None
if not "%errorlevel%"=="0" goto failed

rem Keep the previous executable in dist until its replacement passes.
echo Checking the single-file executable...
"%STAGE%\diffycat.exe" self-test all
if not "%errorlevel%"=="0" goto failed

if not exist "%OUT%\" mkdir "%OUT%" || goto failed
move /Y "%STAGE%\diffycat.exe" "%OUT%\diffycat.exe" >nul
if errorlevel 1 goto failed

popd
echo Output: dist\diffycat\diffycat.exe
exit /b 0

:failed
echo ERROR: DIFFYCAT build or publish failed. 1>&2
popd
exit /b 1
