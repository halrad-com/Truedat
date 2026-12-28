@echo off
setlocal EnableExtensions DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1
set "TD_ARTIFACTS="
set "TD_DIST="

:options
if "%~1"=="" goto paths
if "%~2"=="" goto usage
if /i "%~1"=="--artifacts-root" (
    if defined TD_ARTIFACTS goto usage
    set "TD_ARTIFACTS=%~2"
) else if /i "%~1"=="--distribution-root" (
    if defined TD_DIST goto usage
    set "TD_DIST=%~2"
) else goto usage
shift /1
shift /1
goto options

:paths
REM Isolated builds must redirect both intermediate and final outputs.
if defined TD_ARTIFACTS if not defined TD_DIST goto usage
if defined TD_DIST if not defined TD_ARTIFACTS goto usage
if not defined TD_ARTIFACTS set "TD_ARTIFACTS=%~dp0bin\artifacts"
if not defined TD_DIST set "TD_DIST=%~dp0dist\truedat"
powershell.exe -NoProfile -NonInteractive -Command ^
    "$ErrorActionPreference='Stop'; foreach ($p in $env:TD_ARTIFACTS,$env:TD_DIST) {" ^
    "if ($p -notmatch '^(?:[a-z]:[\\/]|\\\\[^\\]+\\[^\\]+)' -or [IO.File]::Exists($p)) { exit 1 }; [void][IO.Path]::GetFullPath($p) }"
if not "%errorlevel%"=="0" goto usage
for %%d in ("%TD_ARTIFACTS%\.") do set "TD_ARTIFACTS=%%~fd"
for %%d in ("%TD_DIST%\.") do set "TD_DIST=%%~fd"

where dotnet >nul 2>&1
if not "%errorlevel%"=="0" (
    echo ERROR: Install the .NET 10 x64 SDK to build TrueDat.
    exit /b 1
)

REM Report what we are ABOUT to build, up front like MBXHub's script. Read straight from git
REM rather than from the exe, because the exe does not exist yet - and this is the same state
REM the csproj stamps into the binary, so what you see here is what --version will report.
REM Up front matters for the dirty warning especially: knowing the tree is modified is worth
REM more before you spend the build than after it has scrolled past.
set TD_DESC=unknown
set TD_BRANCH=unknown
set TD_DIRTY=
for /f "delims=" %%d in ('git describe --tags --always 2^>nul') do set TD_DESC=%%d
for /f "delims=" %%b in ('git rev-parse --abbrev-ref HEAD 2^>nul') do set TD_BRANCH=%%b
REM The same inputs the exe's own dirty stamp watches (Truedat.csproj): sources, project, targets, schema SQL, resources, the
REM parent-dir schema — untracked included, scratch files and dist/ excluded.
for /f "delims=" %%s in ('git status --porcelain --untracked-files=all -- "Truedat/*.cs" "Truedat/*.csproj" "Truedat/*.targets" "Truedat/Store/Schema/*.sql" "Truedat/Resources/*" "mbxmoods-schema.json" "truedat-tag-names.json" 2^>nul') do set TD_DIRTY=1
echo Source:  %TD_DESC%  (branch %TD_BRANCH%)
if defined TD_DIRTY (
    echo.
    echo *** DIRTY TREE - uncommitted changes under Truedat\ ***
    echo     This binary will NOT be described by commit %TD_DESC%; --version will say +dirty.
    echo     Commit the source first if you intend to ship or commit this build.
    echo.
)

REM Keep SDK intermediates reusable. Never accept an EXE left by an earlier publish.
set "TD_STAGE="
for /f %%g in ('powershell.exe -NoProfile -NonInteractive -Command "[IO.Path]::GetRandomFileName()"') do set "TD_STAGE=%TD_ARTIFACTS%\stage-%%g"
if not defined TD_STAGE exit /b 1
mkdir "%TD_STAGE%" || exit /b 1
echo Publishing TrueDat...
call dotnet publish Truedat/Truedat.csproj -c Release -f net10.0-windows -r win-x64 --self-contained false ^
    --artifacts-path "%TD_ARTIFACTS%" -o "%TD_STAGE%" -p:PublishSingleFile=true -p:PublishTrimmed=false ^
    -p:PublishAot=false -p:PublishReadyToRun=false --nologo
if not "%errorlevel%"=="0" (
    echo ERROR: Publish failed.
    exit /b 1
)
set "TD_EXE=%TD_STAGE%\truedat.exe"
if not exist "%TD_EXE%" (
    echo ERROR: Publish did not produce truedat.exe.
    exit /b 1
)

REM Validate the bundle manifest without starting TrueDat or probing native tools.
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass ^
    -File "%~dp0dist\make-zips.ps1" -ValidateExecutable "%TD_EXE%"
if not "%errorlevel%"=="0" (
    echo ERROR: Published TrueDat bundle validation failed.
    exit /b 1
)

REM Root documents are the masters. Copy them first so a failed copy leaves
REM the previous executable in place. Native tools and LICENSE stay as staged.
if not exist "%TD_DIST%\" mkdir "%TD_DIST%" || exit /b 1
for %%f in (README.md SBOM.md STORE.md mbxmoods-schema.json truedat-tag-names.json) do (
    copy /y "%%f" "%TD_DIST%\%%f" >nul
    if errorlevel 1 (
        echo ERROR: Could not copy %%f to "%TD_DIST%".
        exit /b 1
    )
)
if not exist "%TD_DIST%\assets\" mkdir "%TD_DIST%\assets" || exit /b 1
copy /y "assets\truedat-logo-light.svg" "%TD_DIST%\assets\truedat-logo-light.svg" >nul
if errorlevel 1 exit /b 1
copy /y "%TD_EXE%" "%TD_DIST%\truedat.exe" >nul
if not "%errorlevel%"=="0" (
    echo ERROR: Could not update "%TD_DIST%\truedat.exe" - is it open or locked?
    exit /b 1
)
echo Output: "%TD_DIST%\truedat.exe"
exit /b 0

:usage
echo Usage: build-truedat.cmd [--artifacts-root ^<absolute-directory^> --distribution-root ^<absolute-directory^>]
exit /b 2
