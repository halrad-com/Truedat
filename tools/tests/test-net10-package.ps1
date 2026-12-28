# Verify a private Release package. No builds, downloads, or changes to dist.
# Pass -UnbundledExe from the matching artifacts\bin\Truedat\...\truedat.exe.
param(
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [Parameter(Mandatory, ParameterSetName='Published')][string]$PackageDirectory,
    [Parameter(ParameterSetName='Published')][string]$UnbundledExe,
    [Parameter(Mandatory, ParameterSetName='Negative')][switch]$NegativeOnly
)

$ErrorActionPreference = 'Stop'
$repo = (Get-Item -LiteralPath "$PSScriptRoot\..\..").FullName
$shared = Join-Path $repo 'dist'
$run = Join-Path ([IO.Path]::GetFullPath($EvidenceDirectory)) ("package-" + [guid]::NewGuid().ToString('N'))
if ($run.StartsWith("$shared\", 'OrdinalIgnoreCase')) { throw 'Use private evidence outside dist.' }

function Get-SharedState {
    Get-ChildItem -LiteralPath $shared -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
        "$($_.FullName) $($_.LastWriteTimeUtc.Ticks) $((Get-FileHash -LiteralPath $_.FullName).Hash)"
    }
}

function Test-BuildGuards {
    # Copy the entry point and use only a stub SDK and Windows utilities. A
    # regression in argument handling can only touch this private fake repo.
    $stub = Join-Path $run 'stub repo'
    $out = Join-Path $run 'private distribution'
    $artifacts = Join-Path $run 'private artifacts'
    [IO.Directory]::CreateDirectory($out) | Out-Null
    [IO.Directory]::CreateDirectory("$stub\dist") | Out-Null
    [IO.Directory]::CreateDirectory("$stub\assets") | Out-Null
    Copy-Item -LiteralPath "$repo\assets\truedat-logo-light.svg" -Destination "$stub\assets"
    Copy-Item -LiteralPath "$repo\build-truedat.cmd" -Destination $stub
    Copy-Item -LiteralPath "$shared\make-zips.ps1" -Destination "$stub\dist"
    foreach ($doc in 'README.md','SBOM.md','STORE.md','mbxmoods-schema.json','truedat-tag-names.json') {
        Set-Content -LiteralPath "$stub\$doc" -Value 'fixture'
    }
    $sentinel = Join-Path $out 'truedat.exe'
    Set-Content -LiteralPath $sentinel -Value 'existing distribution'
    $hash = (Get-FileHash -LiteralPath $sentinel).Hash
    @'
@echo off
if /i not "%~1"=="publish" exit /b 98
:option
if "%~1"=="" exit /b 99
if /i "%~1"=="-o" goto stage
shift
goto option
:stage
if not exist "%~2" mkdir "%~2"
if not exist "%~2" exit /b 97
echo %STUB_CASE%>>calls.txt
if "%STUB_CASE%"=="publish" exit /b 7
if "%STUB_CASE%"=="missing" exit /b 0
copy /y "%STUB_EXE%" "%~2\truedat.exe" >nul || exit /b 96
exit /b 0
'@ | Set-Content -LiteralPath "$stub\dotnet.cmd" -Encoding ASCII
    $oldPath = $env:PATH
    $oldCase = $env:STUB_CASE
    $oldExe = $env:STUB_EXE
    Push-Location -LiteralPath $stub
    try {
        $env:PATH = "$stub;$env:SystemRoot\System32;$env:SystemRoot\System32\WindowsPowerShell\v1.0"
        $env:STUB_EXE = if ($UnbundledExe) { $UnbundledExe } else { $sentinel }
        $publishCases = @('publish','missing','unbundled')
        if ($PackageDirectory) {
            # Damage only the assembly name in the private copy's manifest.
            # The deps.json reference and a valid bundle header remain.
            $bytes = [IO.File]::ReadAllBytes("$PackageDirectory\truedat.exe")
            $offset = [Text.Encoding]::ASCII.GetString($bytes).LastIndexOf('TagLibSharp.dll', [StringComparison]::Ordinal)
            if ($offset -lt 0) { throw 'Published EXE lacks TagLibSharp.dll.' }
            $bytes[$offset] = [byte][char]'X'
            [IO.File]::WriteAllBytes("$stub\missing-taglib.exe", $bytes)
            $publishCases += 'missing-taglib'
        }
        foreach ($case in @('invalid','relative') + $publishCases) {
            $env:STUB_CASE = $case
            if ($case -eq 'missing-taglib') { $env:STUB_EXE = "$stub\missing-taglib.exe" }
            $root = if ($case -eq 'relative') { 'relative' } else { $artifacts }
            $options = @('--artifacts-root', $root, '--distribution-root', $out)
            if ($case -eq 'invalid') { $options += '--invalid' }
            & .\build-truedat.cmd @options > "$run\$case.log"
            if ($LASTEXITCODE -eq 0 -or (Get-FileHash -LiteralPath $sentinel).Hash -ne $hash) {
                throw "$case should fail and preserve the existing executable."
            }
        }
        if ((Get-Content -LiteralPath "$stub\calls.txt") -join ',' -ne ($publishCases -join ',')) {
            throw 'Invalid arguments reached publish or a negative case never reached the stub.'
        }
        if ($PackageDirectory) {
            # The output may be outside the repo. The validator must still be found beside the build script.
            $env:STUB_CASE = 'valid'
            $env:STUB_EXE = "$PackageDirectory\truedat.exe"
            & .\build-truedat.cmd --artifacts-root $artifacts --distribution-root $out > "$run\valid.log"
            if ($LASTEXITCODE -ne 0 -or (Get-FileHash $sentinel).Hash -ne (Get-FileHash $env:STUB_EXE).Hash) {
                throw 'A valid package must replace the sentinel outside the repository.'
            }
        }
        if ($PackageDirectory -and (Get-FileHash "$out\assets\truedat-logo-light.svg").Hash -ne (Get-FileHash "$repo\assets\truedat-logo-light.svg").Hash) {
            throw 'The staged README logo is missing or different.'
        }
        if (Test-Path -LiteralPath "$stub\dist\truedat") { throw 'Build wrote to its default dist.' }
    } finally {
        Pop-Location
        $env:PATH = $oldPath
        $env:STUB_CASE = $oldCase
        $env:STUB_EXE = $oldExe
    }
}

function Test-LooseAppHost([string[]]$Files) {
    # A loose build can launch with its DLLs present. The ZIPs would omit them.
    $loose = Join-Path $run 'loose build'
    $reject = Join-Path $run 'rejected archives'
    [IO.Directory]::CreateDirectory("$loose\assets") | Out-Null
    Copy-Item -LiteralPath $UnbundledExe -Destination "$loose\truedat.exe"
    $bin = Split-Path -Parent $UnbundledExe
    foreach ($name in 'truedat.dll','TagLibSharp.dll','truedat.deps.json','truedat.runtimeconfig.json') {
        Copy-Item -LiteralPath "$bin\$name" -Destination $loose
    }
    foreach ($name in $Files) {
        if ($name -ne 'truedat.exe') { Set-Content -LiteralPath "$loose\$name" -Value 'fixture' }
    }
    try {
        & "$shared\make-zips.ps1" -BundleDirectory $loose -OutDir $reject
        throw 'The ZIP script accepted a loose apphost.'
    } catch {
        if ($_.Exception.Message -notlike '*Expected a published .NET single-file executable*') { throw }
    }
    if (Test-Path -LiteralPath $reject) { throw 'The ZIP script wrote output before validation.' }
}

function Test-Launch([string]$Install, [string]$Name) {
    $exe = Join-Path $Install 'truedat.exe'
    foreach ($option in 'version','help') {
        $output = & $exe --no-config "--$option"
        $code = $LASTEXITCODE
        $output | Set-Content -LiteralPath "$run\$Name-$option.log" -Encoding UTF8
        $expected = if ($option -eq 'version') { '^\d+\.\d+\.\d+\.\d+-' } else { '^Usage: truedat.exe' }
        if ($code -ne 0 -or !($output -match $expected)) { throw "$Name --$option failed ($code)." }
    }
}

function Test-Archive([string]$Name, [string]$Prefix, [string[]]$Files) {
    $zip = "$run\archives\$Name.zip"
    $destination = "$run\$Name install $([char]0x00e9)"
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $expected = $Files | ForEach-Object { "$Prefix$_" }
        if (Compare-Object $expected @($archive.Entries.FullName) -CaseSensitive) {
            throw "Unexpected archive layout for $Name."
        }
    } finally { $archive.Dispose() }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $destination)
    $install = Join-Path $destination $Prefix
    foreach ($file in $Files) {
        if ((Get-FileHash -LiteralPath "$install\$file").Hash -ne (Get-FileHash -LiteralPath "$PackageDirectory\$file").Hash) {
            throw "$Name changed $file."
        }
    }
    Test-Launch $install $Name
}

$before = @(Get-SharedState)
[IO.Directory]::CreateDirectory("$run\unrelated cwd") | Out-Null
Write-Host "Package evidence at $run"
try {
    if (!$NegativeOnly) {
        $PackageDirectory = (Get-Item -LiteralPath $PackageDirectory).FullName
        if ($PackageDirectory.StartsWith("$shared\", 'OrdinalIgnoreCase')) { throw 'Use a private package.' }
        if (!$UnbundledExe) {
            $hosts = @(Get-ChildItem -LiteralPath $EvidenceDirectory -Recurse -File -Filter truedat.exe |
                Where-Object { $_.FullName -match '\\bin\\' -and (Test-Path -LiteralPath "$($_.DirectoryName)\truedat.dll") })
            if ($hosts.Count -ne 1) { throw 'Specify -UnbundledExe from the matching Release build.' }
            $UnbundledExe = $hosts[0].FullName
        }
        $UnbundledExe = (Get-Item -LiteralPath $UnbundledExe).FullName
    }
    Test-BuildGuards
    if (!$NegativeOnly) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $update = @('truedat.exe','README.md','SBOM.md','LICENSE','assets/truedat-logo-light.svg')
        $full = $update + @('STORE.md','mbxmoods-schema.json','truedat-tag-names.json',
            'essentia_streaming_extractor_music.exe','ffmpeg.exe','ffprobe.exe')
        if (Test-Path -LiteralPath "$PackageDirectory\ffplay.exe") { $full += 'ffplay.exe' }
        # fpcalc.exe must be in the package folder, or its absence from the ZIP proves nothing.
        if (!(Test-Path -LiteralPath "$PackageDirectory\fpcalc.exe")) { throw 'The package needs fpcalc.exe.' }
        Push-Location -LiteralPath "$run\unrelated cwd"
        try {
            Test-LooseAppHost $full
            & "$shared\make-zips.ps1" -BundleDirectory $PackageDirectory -OutDir "$run\archives"
            Test-Archive 'truedat' 'truedat/' $full
            Test-Archive 'truedat_latest' '' $update
        } finally { Pop-Location }
    }
} finally {
    if (Compare-Object $before @(Get-SharedState)) { throw 'Shared dist changed during verification.' }
}
Write-Host 'Package checks passed.'
