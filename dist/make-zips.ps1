# make-zips.ps1 -- build the two distribution zips into dist\
# (ASCII only: Windows PowerShell reads BOM-less .ps1 as ANSI, and a UTF-8
#  em-dash misdecodes into a curly quote that breaks string parsing.)
#
#   truedat.zip         full bundle: the dist\truedat\ folder (exe + tools + docs),
#                       zipped WITH the folder so it extracts to truedat\.
#                       fpcalc.exe is left out: it belongs in the MusicBee folder.
#   truedat_latest.zip  lightweight updater: truedat.exe + README.md + SBOM.md +
#                       LICENSE at the zip root (drop-in over an existing install)
#
# Both zips include README.md, its local logo, SBOM.md and LICENSE.
# Run after build-truedat.cmd. The exe's version stamp is printed first so a
# stale-exe zip is caught by eye before it ships (the tag-the-build lesson).
#
# Supply both paths for a dry run outside the shared distribution.
# build-truedat.cmd uses -ValidateExecutable alone before copying any files.

[CmdletBinding(DefaultParameterSetName='Zip')]
param(
    [Parameter(ParameterSetName='Zip', Position=0)]
    [ValidateNotNullOrEmpty()][string]$OutDir,
    [Parameter(ParameterSetName='Zip', Position=1)]
    [ValidateNotNullOrEmpty()][string]$BundleDirectory,
    [Parameter(Mandatory, ParameterSetName='Validate')][string]$ValidateExecutable
)

$ErrorActionPreference = 'Stop'

function Assert-TrueDatBundle([string]$Path) {
    # The .NET 10 apphost stores an Int64 header offset just before this
    # signature. A normal build has the signature but leaves the offset zero.
    $bytes = [IO.File]::ReadAllBytes($Path)
    $signature = '8B-12-02-B9-6A-61-20-38-72-7B-93-02-14-D7-A0-32-13-F5-B9-E6-EF-AE-33-18-EE-3B-2D-CE-24-B3-6A-AE'
    $index = [BitConverter]::ToString($bytes).IndexOf($signature, [StringComparison]::Ordinal) / 3
    $header = if ($index -ge 8) { [BitConverter]::ToInt64($bytes, $index - 8) } else { 0 }
    if ($header -lt $index + 32 -or $header -gt $bytes.Length - 12) {
        throw "Expected a published .NET single-file executable at $Path"
    }

    # Read the v6 manifest itself. A dependency can be named in deps.json
    # even when its assembly was omitted from the publish.
    $reader = [IO.BinaryReader]::new([IO.MemoryStream]::new($bytes, $false))
    try {
        $reader.BaseStream.Position = $header
        if ($reader.ReadUInt32() -ne 6) { throw "Unsupported .NET bundle format at $Path" }
        [void]$reader.ReadUInt32() # minor version
        $count = $reader.ReadInt32()
        [void]$reader.ReadString() # bundle ID
        $reader.BaseStream.Position += 40 # deps and runtimeconfig ranges, then flags
        $assemblies = @()
        for ($i = 0; $i -lt $count; $i++) {
            $offset = $reader.ReadInt64()
            $size = $reader.ReadInt64()
            $compressed = $reader.ReadInt64()
            $type = $reader.ReadByte()
            $name = $reader.ReadString()
            $stored = if ($compressed -gt 0) { $compressed } else { $size }
            if ($offset -lt 0 -or $size -le 0 -or $compressed -lt 0 -or $offset -gt $header - $stored) {
                throw "Invalid bundle entry $name at $Path"
            }
            if ($type -eq 1) { $assemblies += $name }
        }
        foreach ($required in 'truedat.dll','TagLibSharp.dll') {
            if ($assemblies -notcontains $required) { throw "Missing bundled assembly $required at $Path" }
        }
    } finally { $reader.Dispose() }

    # Installers know the program by this name. The SDK writes truedat.dll; Truedat.csproj corrects it.
    $original = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path).OriginalFilename
    if ($original -cne 'truedat.exe') { throw "Expected the original filename truedat.exe, found $original at $Path" }
}

if ($PSCmdlet.ParameterSetName -eq 'Validate') {
    Assert-TrueDatBundle $ValidateExecutable
    return
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (!$OutDir) { $OutDir = $PSScriptRoot }
if (!$BundleDirectory) { $BundleDirectory = Join-Path $PSScriptRoot 'truedat' }

# List the shipping files explicitly. Never include local settings, staging
# files, or a stray managed DLL that could mask a broken single-file publish.
$bundle = Get-Item -LiteralPath $BundleDirectory
if (!$bundle.PSIsContainer) { throw "Expected a bundle directory at $BundleDirectory" }
$source = $bundle.FullName.TrimEnd('\')
$latestFiles = @('truedat.exe','README.md','SBOM.md','LICENSE','assets/truedat-logo-light.svg')
$fullFiles = $latestFiles + @('STORE.md','mbxmoods-schema.json','truedat-tag-names.json',
    'essentia_streaming_extractor_music.exe','ffmpeg.exe','ffprobe.exe')
if (Test-Path -LiteralPath "$source\ffplay.exe" -PathType Leaf) { $fullFiles += 'ffplay.exe' }
foreach ($name in $fullFiles) {
    if (!(Test-Path -LiteralPath "$source\$name" -PathType Leaf)) { throw "Missing $name in $source" }
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
if ("$destination\".StartsWith("$source\", [StringComparison]::OrdinalIgnoreCase) -or [IO.File]::Exists($destination)) {
    throw "Choose an output directory outside $source"
}
$fullZip = Join-Path $destination 'truedat.zip'
$latestZip = Join-Path $destination 'truedat_latest.zip'
foreach ($zip in $fullZip,$latestZip) {
    if (Test-Path -LiteralPath $zip -PathType Container) { throw "Expected a file path at $zip" }
}

$exe = Join-Path $source 'truedat.exe'
Assert-TrueDatBundle $exe
Write-Host "exe:     $exe"
$version = & $exe --no-config --version
if ($LASTEXITCODE -ne 0 -or !$version) { throw 'Could not verify truedat.exe --version.' }
Write-Host "version: $version"
[IO.Directory]::CreateDirectory($destination) | Out-Null

function Write-DistributionZip([string]$Path, [string]$Prefix, [string[]]$Files) {
    Write-Host "building $Path ..."
    $temp = Join-Path $destination ([IO.Path]::GetRandomFileName())
    $archive = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $Files) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, "$source\$name", "$Prefix$name", [IO.Compression.CompressionLevel]::Optimal
            ) | Out-Null
        }
    } finally { $archive.Dispose() }
    Move-Item -LiteralPath $temp -Destination $Path -Force
}

Write-DistributionZip $fullZip 'truedat/' $fullFiles
Write-DistributionZip $latestZip '' $latestFiles
Write-Host ""
Get-Item -LiteralPath $fullZip, $latestZip | ForEach-Object {
    Write-Host ("{0,-20} {1,14:N0} bytes   {2}" -f $_.Name, $_.Length, $_.LastWriteTime)
}
