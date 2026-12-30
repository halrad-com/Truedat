# Checks .githooks/data-gate.sh: which added lines and commit messages it blocks. Exit 1 on any failure.
# The paths it must block are put together here from parts, so this file passes the gate itself.
$ErrorActionPreference = 'Stop'
$script:failures = 0
function Assert($cond, $msg) {
    if ($cond) { Write-Host "PASS  $msg" }
    else { Write-Host "FAIL  $msg" -ForegroundColor Red; $script:failures++ }
}
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$gate = (Join-Path $repo '.githooks\data-gate.sh') -replace '\\', '/'
$sh = Join-Path (Split-Path -Parent (Split-Path -Parent (Get-Command git).Source)) 'bin\sh.exe'
if (-not (Test-Path -LiteralPath $sh)) { $sh = (Get-Command sh).Source }

# The gate's exit code for these arguments, with $stdin as its input.
function Invoke-Gate([string]$arguments, [string]$stdin = '', [string]$dir = $repo) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $sh
    $psi.Arguments = '"' + $gate + '" ' + $arguments
    $psi.WorkingDirectory = $dir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardError = $true; $psi.RedirectStandardOutput = $true
    $p = [System.Diagnostics.Process]::Start($psi)
    $err = $p.StandardError.ReadToEndAsync(); $out = $p.StandardOutput.ReadToEndAsync()
    $p.StandardInput.Write($stdin); $p.StandardInput.Close()
    $p.WaitForExit()
    [void]$err.Result; [void]$out.Result
    return $p.ExitCode
}
function Patch([string]$line) { return Invoke-Gate 'patch notes.md' ("+$line`n") }

$u = 'Us' + 'ers'
$name = 'some' + 'one'
Assert ((Patch "see C:\$u\$name\music") -eq 1) 'patch: a drive-letter profile path is blocked'
Assert ((Patch "`"path`": `"D:\\\\$u\\\\$name\\\\music`"") -eq 1) 'patch: and its escaped form inside JSON'
Assert ((Patch "see /c/$u/$name/music") -eq 1) 'patch: the same path as Git Bash writes it is blocked'
Assert ((Patch "see /mnt/d/$u/$name/music") -eq 1) 'patch: and as WSL writes it'
Assert ((Patch ("see c:\" + $u.ToLower() + "\$name\music")) -eq 1) 'patch: in other capitals it is still blocked'
Assert ((Patch ("see /C/" + $u.ToUpper() + "/$name")) -eq 1) 'patch: also in the Git Bash form'
Assert ((Patch "see C:\$u\you\music and /c/$u/<you>/music and /mnt/c/$u/builder/x") -eq 0) 'patch: placeholder names pass in every form'
Assert ((Patch "see C:\$u\you\music and /c/$u/$name/music") -eq 1) 'patch: a real name beside a placeholder is still blocked'
Assert ((Patch "see src/c/$u/readme and lib/mnt/c/$u/x") -eq 0) 'patch: a folder inside the repository that happens to have these names passes'
Assert ((Patch 'nothing of the kind') -eq 0) 'patch: a clean line passes'

$work = Join-Path $env:TEMP ('gate-test-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
function Message([string]$text) {
    $file = Join-Path $work 'COMMIT_EDITMSG'
    [IO.File]::WriteAllText($file, $text)
    return Invoke-Gate ('message "' + ($file -replace '\\', '/') + '"')
}
Assert ((Message "fix: a thing`n`nIt was wrong.`n") -eq 0) 'message: a clean commit message passes'
Assert ((Message "fix: a thing`n`nSeen in C:\$u\$name\music.`n") -eq 1) 'message: a profile path in a commit message is blocked'
Assert ((Message "fix: a thing`n`nSeen in /c/$u/$name/music.`n") -eq 1) 'message: in the Git Bash form too'
Assert ((Message "fix: a thing`n# On branch main, C:\$u\$name\repo`n") -eq 0) 'message: a comment line, which git takes out, is not read'
Assert (Test-Path -LiteralPath (Join-Path $repo '.githooks\commit-msg')) 'message: a commit-msg hook is there to run the check'

# A commit whose files are clean and whose message is not: the check a push makes.
$r = Join-Path $work 'repo'
[IO.Directory]::CreateDirectory($r) | Out-Null
$ErrorActionPreference = 'Continue'
& git -C $r init -q -b main
[IO.File]::WriteAllText((Join-Path $r 'a.md'), "x`n")
& git -C $r add a.md
& git -C $r -c user.name=t -c user.email=t@example.com -c core.hooksPath=nohooks commit -q -m "one"
[IO.File]::WriteAllText((Join-Path $r 'a.md'), "y`n")
& git -C $r add a.md
& git -C $r -c user.name=t -c user.email=t@example.com -c core.hooksPath=nohooks commit -q -m "two, seen in C:\$u\$name\music"
$ErrorActionPreference = 'Stop'
Assert ((Invoke-Gate 'commits HEAD~1' '' $r) -eq 0) 'commits: a commit with a clean message passes'
Assert ((Invoke-Gate 'commits HEAD~1..HEAD' '' $r) -eq 1) 'commits: a profile path in the message of a commit to be pushed is blocked'

Write-Host ''
if ($script:failures -gt 0) { Write-Host "$($script:failures) FAILURES" -ForegroundColor Red; exit 1 }
Write-Host 'ALL PASS'; exit 0
