#requires -Version 7.6
# Run against a prebuilt .NET 10 assembly. Every fixture path except the lexical normalization
# examples is relative to a fresh case folder. No scan, installation or session settings are used.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Assembly,
    [Parameter(Mandatory)] [string] $WorkRoot
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'These cases require Windows paths.' }

$engine = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Assembly).Path).GetType('Truedat.InstallationLocations', $true)
$resolve = $engine.GetMethod('Resolve', [Reflection.BindingFlags]'Static,NonPublic')
$normalize = $engine.GetMethod('Normalize', [Reflection.BindingFlags]'Static,NonPublic')
$fixtures = Get-Content -LiteralPath "$PSScriptRoot\installation-locations-v1.json" -Raw | ConvertFrom-Json -AsHashtable
$run = [IO.Directory]::CreateDirectory((Join-Path $WorkRoot ('locations-' + [guid]::NewGuid().ToString('N')))).FullName

function Get-FixturePath([string]$Relative) {
    if (!$Relative) { return $null }
    $path = [IO.Path]::GetFullPath($Relative, $caseRoot)
    if (!$path.StartsWith("$caseRoot\", [StringComparison]::OrdinalIgnoreCase)) { throw "Outside fixture: $Relative" }
    return $path
}

function Get-FixtureState {
    (Get-ChildItem -LiteralPath $caseRoot -Recurse -Force | Sort-Object FullName | ForEach-Object {
        # Directory timestamps can change when the sandbox first reads a child.
        if ($_.PSIsContainer) { "$($_.FullName)\" }
        else { "$($_.FullName)|$($_.LastWriteTimeUtc.Ticks)|$((Get-FileHash -LiteralPath $_.FullName).Hash)" }
    }) -join '|'
}

foreach ($example in $fixtures.normalize) {
    $actual = $normalize.Invoke($null, @($example[0]))
    if ($actual -cne $example[1]) { throw "Normalize $($example[0]) returned '$actual', expected '$($example[1])'." }
}

$index = 0
foreach ($test in $fixtures.cases) {
    $caseRoot = Join-Path $run ([string] (++$index))
    $config = Get-FixturePath 'Local/halrad'
    [void][IO.Directory]::CreateDirectory($config)
    $program = Get-FixturePath $test.program
    [void][IO.Directory]::CreateDirectory($program)
    foreach ($folder in $test['folders']) { [void][IO.Directory]::CreateDirectory((Get-FixturePath $folder)) }
    foreach ($file in $test['files']) {
        $path = Get-FixturePath $file
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        [IO.File]::WriteAllText($path, '')
    }

    $saved = @{ version = $fixtures.version; installs = @() }
    foreach ($name in $test['installs']) {
        $spec = $fixtures.installs[$name]
        $entry = @{ libraries = @(foreach ($library in $spec.libraries) { Get-FixturePath $library }) }
        foreach ($key in 'musicBee','storage','truedat','tools','data','fpcalc') {
            if (!$spec[$key]) { continue }
            $entry[$key] = Get-FixturePath $spec[$key]
            if ($spec[$key] -ne $test['missing']) { [void][IO.Directory]::CreateDirectory($entry[$key]) }
        }
        $saved.installs += $entry
    }
    if ($test['downloads']) { $saved.downloads = Get-FixturePath $test.downloads }
    if ($test['malformed']) { [IO.File]::WriteAllText("$config\locations.json", '{') }
    elseif ($test['installs']) { [IO.File]::WriteAllText("$config\locations.json", ($saved | ConvertTo-Json -Depth 6)) }
    if ($test['catalogFolder']) {
        $old = @{ catalogFolder = Get-FixturePath $test.catalogFolder }
        [IO.File]::WriteAllText("$config\catalogs.json", ($old | ConvertTo-Json))
    }

    $before = Get-FixtureState
    $inputs = @($program, (Get-FixturePath $test['musicBee']), (Get-FixturePath $test['storage']),
        (Get-FixturePath 'Roaming'), (Get-FixturePath 'Local'))
    $result = $resolve.Invoke($null, $inputs)
    if ($before -cne (Get-FixtureState)) { throw "$($test.id) changed the file tree." }
    if ($result.Ambiguous -ne [bool]$test.expect['ambiguous']) { throw "$($test.id) ambiguity mismatch." }
    if (!$test['warn'] -and $result.Warnings.Count) { throw "$($test.id) unexpected warning: $($result.Warnings)" }
    foreach ($part in $test['warn']) {
        if (!($result.Warnings -join ' ').Contains($part)) { throw "$($test.id) missing warning for '$part'." }
    }
    foreach ($key in $test.expect.Keys) {
        $expected = $test.expect[$key]
        $actual = $result.$key
        if ($key -eq 'libraries') {
            $expected = @(foreach ($library in $expected) { Get-FixturePath $library }) -join '|'
            $actual = $actual -join '|'
        } elseif ($key -notin 'source','ambiguous') { $expected = Get-FixturePath $expected }
        if ($actual -ne $expected) { throw "$($test.id) $key returned '$actual', expected '$expected'." }
    }
}
"Passed $index installation cases and $($fixtures.normalize.Count) path checks. Fixtures: $run"
