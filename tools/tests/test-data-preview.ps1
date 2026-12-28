#requires -Version 7.6
# Run with PowerShell 7.6+ on Windows against an isolated .NET 10 build directory.
# Only the unique disposable subdirectory created here is used for fixture data.
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$WorkRoot)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$root = Join-Path ([IO.Path]::GetFullPath($WorkRoot)) ("data-" + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$asm = [Reflection.Assembly]::LoadFrom([IO.Path]::ChangeExtension($Exe,'dll'))
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$install = $asm.GetType('Truedat.InstallationLocations').GetMethod('Resolve',$flags)
$resolve = $asm.GetType('Truedat.LibraryLocations').GetMethod('Resolve',$flags)
$libraryId = $asm.GetType('Truedat.Store.StoreLocation').GetMethod('LibraryId',$flags)
$spec = Get-Content -Raw -LiteralPath "$PSScriptRoot\locations-v1.json" | ConvertFrom-Json
function Require-Result($Condition,[string]$Message) { if (!$Condition) { throw $Message } }
function New-TestFolder([string]$Name) { [IO.Directory]::CreateDirectory($Name) | Out-Null }
function Get-FilesDigest([string]$Folder) {
    @(Get-ChildItem -LiteralPath $Folder -Recurse -Force | Sort-Object FullName | ForEach-Object {
        $_.FullName
        if (!$_.PSIsContainer) { (Get-FileHash -LiteralPath $_.FullName).Hash }
    }) -join '|'
}
# A drive letter nothing uses: where a portable MusicBee was before its letter changed.
$used = [IO.DriveInfo]::GetDrives().Name | ForEach-Object { $_[0] }
$free = [string](68..90 | ForEach-Object { [char]$_ } | Where-Object { $_ -notin $used } | Select-Object -Last 1)
foreach ($c in $spec.cases) {
    $base = Join-Path $root $c.id
    $bee = "$base\MusicBee"
    $storage = "$bee\AppData"
    $data = "$storage\waxmatter"
    $lib = "$bee\Library"
    $local = "$base\Local"
    $folder = "$data\Studio"
    $marker = "$folder\library.json"
    New-TestFolder $data
    if ($c.layout -ne 'missing') { New-TestFolder $lib }
    $setup = $install.Invoke($null, [object[]]@("$storage\truedat",$bee,$storage,"$base\Roaming",$local))
    $binding = [ordered]@{ version=1; library='Library'; state='ready'; id='abcdef0123456789' }
    $moods = $store = $null
    if ($c.layout -in 'copying','copy-args','copy-other','letter-copying','own-letter-copying') { $binding.state = 'copying' }
    if ($c.layout -eq 'unknown') { $binding.state = 'pending' }
    if ($c.layout -eq 'future') { $binding.version = 2 }
    if ($c.layout -eq 'escape') { $binding.library = '..\Library' }
    if ($c.layout -eq 'unrelated') { $binding.library = "$base\Other\Library" }
    if ($c.layout -eq 'spelling') { $binding.library = ('\\?\' + $lib.ToUpperInvariant() + '\').Replace('\','/') }
    if ($c.layout -in 'old-args','drive-args','same-store') {
        $binding.movedFrom = @{ library='Library'; startedUtc='2026-01-01T00:00:00Z' }
        if ($c.layout -ne 'same-store') {
            $binding.movedFrom.store = 'Library'
            $moods = "$lib\mbxmoods.json"
            $store = "$lib\truedat.db"
        } else { $store = "$local\truedat\$($binding.id)\truedat.db" }
    }
    if ($c.layout -like 'letter-*') {
        $from = if ($c.layout -eq 'letter-full') { $lib } else { 'Library' }
        $binding.movedFrom = @{ library=$from; store=$from; startedUtc='2026-01-01T00:00:00Z' }
        $moods = "$free$($lib.Substring(1))\mbxmoods.json"
        $store = "$free$($lib.Substring(1))\truedat.db"
    }
    if ($c.layout -eq 'custom') {
        $moods = "$base\Other\mbxmoods.json"
        $store = "$base\Other\truedat.db"
    }
    if ($c.layout -eq 'copy-args') {
        $moods = "$folder\truedat\mbxmoods.json"
        $store = "$folder\truedat\truedat.db"
    }
    if ($c.layout -like 'own-letter*') {
        $name = if ($c.layout -eq 'own-letter') { 'mbxmoods.json' } else { 'mbxmoods-other.json' }
        $moods = "$free$($folder.Substring(1))\truedat\$name"
        $store = "$free$($folder.Substring(1))\truedat\truedat.db"
    }
    if ($c.layout -eq 'copy-other') {
        $moods = "$folder\truedat\mbxmoods-other.json"
        $store = "$folder\other.db"
    }
    if ($c.layout -in 'old','old-network','unrelated','mixed','corrupt','future') {
        [IO.File]::WriteAllText("$lib\mbxmoods.json",'{"tracks":[]}')
    }
    if ($c.layout -notin 'old','old-network','new','hub-only','missing') {
        New-TestFolder $folder
        [IO.File]::WriteAllText($marker,($binding | ConvertTo-Json -Depth 5))
    }
    if ($c.layout -eq 'new') { New-TestFolder "$data\Library" }
    if ($c.layout -eq 'hub-only') {
        New-TestFolder "$storage\MBXHub"
        [IO.File]::WriteAllText("$storage\MBXHub\mbxmoods.json",'{}')
    }
    if ($c.layout -eq 'corrupt') { [IO.File]::WriteAllText($marker,'{') }
    if ($c.layout -in 'double','same-leaf','mixed') {
        New-TestFolder "$data\Library"
        if ($c.layout -eq 'same-leaf') { $binding.library = "$base\Other\Library" }
        $content = if ($c.layout -eq 'mixed') { '{' } else { $binding | ConvertTo-Json -Depth 5 }
        [IO.File]::WriteAllText("$data\Library\library.json",$content)
    }
    $network = [Func[string,bool]]{ param($p) ($c.layout -in 'network','same-store' -and $p -eq $storage) -or
        ($c.layout -eq 'old-network' -and $p -eq $lib) }
    $before = Get-FilesDigest $base
    $r = $resolve.Invoke($null, [object[]]@($setup,$lib,$moods,$store,$local,$network))
    $why = "Case $($c.id) $($c.description)"
    Require-Result ($r.State -eq $c.state) "$why expected $($c.state), got $($r.State) $($r.Warnings)"
    if ($c.layout -eq 'double') { Require-Result ($r.Reason.Contains($folder) -and $r.Reason.Contains("$data\Library")) "$why missing paths" }
    if ($c.layout -in 'mixed','corrupt','future') { Require-Result ($r.Warnings -like '*library.json*') "$why missing warning" }
    $id = if ($c.layout -eq 'old-network') { $libraryId.Invoke($null,@($lib)) } else { $binding.id }
    foreach ($field in 'catalog','store') {
        $expected = $null
        if ($c.$field) {
            $file = if ($field -eq 'store') { 'truedat.db' } else { 'mbxmoods.json' }
            $dir = "$($spec.locations.($c.$field))".Replace('{id}',$id)
            $expected = if ($c.$field -eq 'letter') { "$free$($lib.Substring(1))\$file" } else { [IO.Path]::GetFullPath("$base\$dir\$file") }
        }
        Require-Result ($r.$field -eq $expected) "$why $field should be '$expected', got '$($r.$field)'"
    }
    Require-Result ($before -eq (Get-FilesDigest $base)) "$why preview wrote to the fixture"
}
"Passed $($spec.cases.Count) library and store cases."

function Invoke-DataCase([string[]]$Options,[int]$Exit=0) {
    $text = (& $Exe --data @Options 2>&1 | Out-String).Trim()
    Require-Result ($LASTEXITCODE -eq $Exit) "Expected exit $Exit for $Options, got $LASTEXITCODE. $text"
    return $text
}
function New-CatalogZip([string]$Path,[int]$Count) {
    $zip = [IO.Compression.ZipFile]::Open($Path,[IO.Compression.ZipArchiveMode]::Create)
    try {
        $writer = [IO.StreamWriter]::new($zip.CreateEntry('mbxmoods.json').Open())
        try { $writer.Write('{"tracks":[],"test":"' + ('A' * $Count) + '"}') } finally { $writer.Dispose() }
    } finally { $zip.Dispose() }
}
function Get-PlanToken($Report) {
    Require-Result ($Report.trimCommand -match '--trim ([0-9a-f]{64})$') 'Missing review command'
    return $Matches[1]
}
$folder = "$root\Music & Sound's Library"
New-TestFolder $folder
$cat = "$folder\mbxmoods.json"
$db = "$folder\truedat.db"
[IO.File]::WriteAllText($cat,'{"tracks":[]}')
# Two 512-byte pages, with matching change counters and a current page count.
$bytes = [byte[]]::new(1024)
[Text.Encoding]::ASCII.GetBytes('SQLite format 3').CopyTo($bytes,0)
$bytes[16] = 2
$bytes[27] = $bytes[95] = 1
$bytes[31] = 2
[IO.File]::WriteAllBytes($db,$bytes)
New-CatalogZip "$cat.bak.20261201.120000.zip" 300
New-CatalogZip "$cat.bak.20261202.120000.zip" 350
New-CatalogZip "$cat.bak.20261203.120000.zip" 5
New-CatalogZip "$cat.bak.20261204.120000.zip" 8
foreach ($index in 1..3) {
    $backup = "$db.bak.v7.2026120$index-110000"
    [IO.File]::WriteAllBytes($backup,$bytes)
    [IO.File]::SetLastWriteTimeUtc($backup,[DateTime]::new(2026,12,$index,11,0,0,[DateTimeKind]::Utc))
}
$guarded = @("$cat.bak.20261205.120000.zip","$cat.bak.personal.zip","$db.bak.v7.20261204-110000",
    "$db.damaged.20261201.110000.db","$folder\mbxmoods-snapshot-20261201.zip","$folder\mbxmoods-reset-20261202.zip",
    "$folder\mbxmoods-exclude.json","$folder\mbxmoods-review.json","$folder\Track.mp3")
foreach($file in $guarded){ [IO.File]::WriteAllText($file,'do not change') }
$guarded += @($cat,$db,"$cat.bak.20261202.120000.zip","$cat.bak.20261204.120000.zip","$db.bak.v7.20261203-110000")
$hashes = @{}
foreach($file in $guarded) { $hashes[$file] = (Get-FileHash -LiteralPath $file).Hash }
# A missing current file makes every backup in its group a recovery candidate.
$isolated = "$root\Recovery"
New-TestFolder $isolated
New-CatalogZip "$isolated\mbxmoods.json.bak.20261101.010203.zip" 100
New-CatalogZip "$isolated\mbxmoods.json.bak.20261102.010203.zip" 100
$recovery = Invoke-DataCase @($isolated,'--json') | ConvertFrom-Json
Require-Result (!$recovery.trimCommand -and $recovery.files.Count -eq 2) 'Missing live catalog must protect recovery files'
[IO.File]::WriteAllText("$isolated\mbxmoods.json",'')
$recovery = Invoke-DataCase @($isolated,'--json') | ConvertFrom-Json
Require-Result (!$recovery.trimCommand -and $recovery.files.Count -eq 3) 'Empty live catalog must protect recovery files'
# A plausible SQLite header alone cannot make a truncated backup a keeper.
$broken = "$db.bak.20261206.110000.db"
foreach ($length in 1023,512) {
    [IO.File]::WriteAllBytes($broken,$bytes[0..($length-1)])
    [IO.File]::SetLastWriteTimeUtc($broken,[DateTime]::new(2026,12,6,11,0,0,[DateTimeKind]::Utc))
    $test = Invoke-DataCase @($folder,'--json') | ConvertFrom-Json
    $protected = @($test.files | Where-Object { $_.path -in @($broken,"$db.bak.v7.20261203-110000") -and !$_.eligible })
    Require-Result ($protected.Count -eq 2) "Truncated database displaced a keeper ($length bytes)"
}
$guarded += $broken
$hashes[$broken] = (Get-FileHash -LiteralPath $broken).Hash
# A readable central directory with a bad CRC must stop cleanup before the first delete.
$split = "$root\Split"
New-TestFolder $split
[IO.File]::WriteAllText("$split\mbxmoods.json.1",'{"tracks":{}}')
$prior = "$split\mbxmoods.json.bak.20261101.010203.zip"
$keeper = "$split\mbxmoods.json.bak.20261102.010203.zip"
New-CatalogZip $prior 100
New-CatalogZip $keeper 100
$zipBytes = [IO.File]::ReadAllBytes($keeper)
$directory = [BitConverter]::ToInt32($zipBytes, $zipBytes.Length - 6)
$zipBytes[$directory+16] = $zipBytes[$directory+16] -bxor 1
[IO.File]::WriteAllBytes($keeper,$zipBytes)
$splitPlan = Invoke-DataCase @($split,'--json') | ConvertFrom-Json
$splitToken = Get-PlanToken $splitPlan
Invoke-DataCase @($split,'--trim',$splitToken) 5 | Out-Null
Require-Result ((Test-Path -LiteralPath $prior) -and (Test-Path -LiteralPath $keeper)) 'Failed ZIP verification must leave backups alone'
$busy = "$db.bak.v7.20261201-110000"
[IO.File]::WriteAllText("$busy-wal",'busy')
$held = Invoke-DataCase @($folder,'--json') | ConvertFrom-Json
Require-Result (!($held.files | Where-Object { $_.path -eq $busy -and $_.eligible })) 'Store with a WAL must be protected'
[IO.File]::Delete("$busy-wal")
# An interrupted move never authorizes cleanup in the old folder.
New-TestFolder "$root\AppData\waxmatter\Library"
$note = @{ version=1; state='copying'; library=$folder; id='abcdef0123456789' }
[IO.File]::WriteAllText("$root\AppData\waxmatter\Library\library.json",($note | ConvertTo-Json))
$pending = Invoke-DataCase @($folder,'--musicbee-storage',"$root\AppData",'--json') | ConvertFrom-Json
Require-Result ($pending.state -eq 'copying' -and !$pending.trimCommand -and !$pending.reclaimableBytes) 'Pending move must block cleanup'
$start = Get-FilesDigest $folder
$all = Invoke-DataCase @($folder,'--json','--keep-backups','0') | ConvertFrom-Json
Require-Result (!$all.trimCommand -and $all.reclaimableBytes -eq 0) 'Keep all must never offer cleanup'
$cli = @('--library',$folder,'--keep-backups','1')
$preview = Invoke-DataCase ($cli + '--json') | ConvertFrom-Json
$eligible = @($preview.files | Where-Object eligible)
Require-Result ($eligible.Count -eq 4 -and $preview.trimCommand.Contains("Sound''s")) "Expected four eligible backups. $($preview | ConvertTo-Json -Depth 3)"
Require-Result ($preview.reclaimableBytes -eq ($eligible | Measure-Object -Property bytes -Sum).Sum) 'Incorrect eligible bytes'
$token = Get-PlanToken $preview
Invoke-DataCase @($folder,'--keep-backups','0','--trim',$token) 2 | Out-Null
Invoke-DataCase @($folder,'--view','--trim',$token) 2 | Out-Null
Invoke-DataCase @($folder,'--musicbee-storage',"$root\AppData",'--trim',$token) 2 | Out-Null
Require-Result ((& $Exe --help all | Out-String).Contains('--musicbee-storage')) 'Help must name --musicbee-storage, which other programs look for'
$report = "$root\example.html"
Invoke-DataCase ($cli + @('--html',$report)) | Out-Null
$markup = Get-Content -LiteralPath $report -Raw
Require-Result ($markup.Contains('Music &amp; Sound') -and $markup.Contains($token)) 'HTML escaping or command mismatch'
Invoke-DataCase ($cli + @('--html',$report)) 5 | Out-Null
Invoke-DataCase ($cli + @('--html',"$folder\inside.html")) 2 | Out-Null
Invoke-DataCase ($cli + @('--trim','bad-token')) 2 | Out-Null
Invoke-DataCase ($cli + @('--trim',$token,'--json')) 2 | Out-Null
Invoke-DataCase ($cli + '--reset') 2 | Out-Null
Invoke-DataCase @($folder,'--keep-backups','-1') 2 | Out-Null
Require-Result ($start -eq (Get-FilesDigest $folder)) 'Preview or rejection changed a file'
[IO.File]::WriteAllText("$cat.writer.lock",'busy')
Invoke-DataCase ($cli + @('--trim',$token)) 5 | Out-Null
Require-Result ([IO.File]::ReadAllText("$cat.writer.lock") -eq 'busy') 'Replaced a writer lock'
[IO.File]::Delete("$cat.writer.lock")
New-CatalogZip "$cat.bak.20261201.120000-2.zip" 20
Invoke-DataCase ($cli + @('--trim',$token)) 2 | Out-Null
Require-Result (Test-Path -LiteralPath $eligible[0].path) 'Stale cleanup removed a file'
$fresh = Invoke-DataCase ($cli + '--json') | ConvertFrom-Json
$token = Get-PlanToken $fresh
Invoke-DataCase ($cli + @('--trim',$token)) | Out-Null
foreach ($item in $fresh.files | Where-Object eligible) {
    Require-Result (!(Test-Path -LiteralPath $item.path)) "Backup still present: $($item.path)"
}
foreach($file in $guarded) {
    Require-Result ((Get-FileHash -LiteralPath $file).Hash -eq $hashes[$file]) "Modified protected file: $file"
}
Invoke-DataCase ($cli + @('--trim',$token)) 2 | Out-Null
Require-Result (!(Test-Path -LiteralPath "$cat.writer.lock") -and !(Test-Path -LiteralPath "$db.writer.lock")) 'Cleanup leaked a lock'
$final = Invoke-DataCase ($cli + '--json') | ConvertFrom-Json
Require-Result (!$final.trimCommand -and $final.reclaimableBytes -eq 0) 'Expected no more work'
"Passed CLI, HTML, writer lock, stale plan and trim checks. Synthetic test report: $report"
