#requires -Version 7.2
<#
.SYNOPSIS
Run the 555-N data checks in a disposable Windows VM, offline, with prebuilt full packages.
.DESCRIPTION
Use a fresh local evidence directory and a small synthetic fixture directory (at least
four distinct MP3/FLAC files). Never use a machine with a live library or shared stage.
The old scanner sweeps drive roots even with --stage-dir. Test dependency only: Python
3.11+ with standard sqlite3, for exact storage classes and binary vector comparisons.
Pass -SourceSha and -SourceDirty when the VM has no Git checkout. The manifest records
the checkout separately from the version and SHA-256 of each actual package.
.EXAMPLE
./test-net10-migration.ps1 -BaselineExe C:\old\truedat.exe -CandidateExe C:\new\truedat.exe -FixtureRoot C:\tones -EvidenceDirectory C:\runs\pair1
#>
[CmdletBinding(DefaultParameterSetName='Pair')]
param(
    [Parameter(Mandatory)] [string] $BaselineExe,
    [Parameter(Mandatory, ParameterSetName='Pair')] [string] $CandidateExe,
    [Parameter(Mandatory, ParameterSetName='Baseline')] [switch] $BaselineOnly,
    [Parameter(Mandatory)] [string] $FixtureRoot,
    [Parameter(Mandatory)] [string] $EvidenceDirectory,
    [string] $PythonExe = 'python.exe',
    [ValidatePattern('^[a-fA-F0-9]{40}$')] [string] $SourceSha,
    [ValidateSet('dirty','clean')] [string] $SourceDirty
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Run in a disposable Windows environment.' }
if (!$SourceSha -and (Get-Command git.exe -ErrorAction SilentlyContinue)) {
    $commit = git.exe -C $PSScriptRoot rev-parse HEAD 2>$null
    if ($LASTEXITCODE -eq 0) {
        $SourceSha = $commit
        $status = git.exe -C $PSScriptRoot status --porcelain 2>$null
        if ($LASTEXITCODE -eq 0) { $SourceDirty = if ($status) { 'dirty' } else { 'clean' } }
    }
}
$drives = foreach ($drive in [IO.DriveInfo]::GetDrives()) {
    $local = $drive.DriveType.ToString() -in 'Fixed','Removable','Ram'
    if ($local -and $drive.IsReady) {
        $stage = [IO.Path]::Combine($drive.Name, '.truedat-tmp')
        if (Test-Path -LiteralPath $stage) {
            $item = Get-Item -LiteralPath $stage -Force
            if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
                (Get-ChildItem -LiteralPath $stage -Force | Select-Object -First 1)) {
                throw "Unsafe shared scanner stage at $stage. Use a fresh disposable machine."
            }
        }
    }
    [ordered]@{ root = $drive.Name; type = $drive.DriveType.ToString(); ready = $drive.IsReady }
}
$context = [ordered]@{
    sourceSha = $SourceSha
    sourceDirty = $SourceDirty
    drives = @($drives)
    baseline = (Get-Item -LiteralPath $BaselineExe).FullName
    candidate = if (!$BaselineOnly) { (Get-Item -LiteralPath $CandidateExe).FullName }
    fixtures = (Get-Item -LiteralPath $FixtureRoot).FullName
    evidence = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceDirectory)
}
# Preserve the environment metadata as a single argument even under PowerShell 7.2.
$payload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($context | ConvertTo-Json -Compress -Depth 4)))
@'
import base64, copy, hashlib, json, os, platform, re, shutil, sqlite3, struct, subprocess, sys, time
from contextlib import closing
from pathlib import Path

context = json.loads(base64.b64decode(sys.argv[1]))
root = Path(context["evidence"]).resolve()
fixtures = Path(context["fixtures"]).resolve()
manifest = dict(context, os=platform.platform(), python=sys.version, sqlite=sqlite3.sqlite_version,
                packages={}, commands=[], captures={}, comparisons={}, failures=[],
                separateChecks=["self-test and schema upgrade fixtures", "external scripts",
                                "Hub and Glass Onion readers", "performance matrix"])
files = {"catalog":"mbxmoods.json", "sidecar":"mbxmoods.mbxs", "companion":"mbxedges.v1.json"}
dbfile = "truedat.db"
receipt = "store-result.json"

def require(condition, message):
    if not condition:
        raise ValueError(message)

def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()

def save(path, data):
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False), encoding="utf-8")

def read(path):
    return json.loads(path.read_bytes())

def prepare(label):
    exe = Path(context[label]).resolve(strict=True)
    package = root / label
    package.mkdir()
    hashes = {}
    for name in ("essentia_streaming_extractor_music.exe", "ffmpeg.exe", "ffprobe.exe",
                 "fpcalc.exe", "truedat-tag-names.json", "mbxmoods-schema.json", "truedat.exe"):
        source = exe if name == "truedat.exe" else exe.parent / name
        dest = package / name
        shutil.copy2(source, dest)
        hashes[name] = digest(dest)
        require(hashes[name] == digest(source), "Package copy changed " + name)
        if label == "candidate" and name.endswith(".json"):
            # Two worktrees of the same commit can have different checkout line endings.
            # Record both raw hashes and pin the disposable inputs to the baseline bytes.
            reference = root / "baseline" / name
            if hashes[name] != digest(reference):
                require(dest.read_bytes().replace(b"\r\n", b"\n") == reference.read_bytes().replace(b"\r\n", b"\n"),
                        "Resource mismatch " + name)
                manifest.setdefault("checkoutLineEndings", {})[name] = hashes[name]
                shutil.copy2(reference, dest)
                hashes[name] = digest(dest)
        if label == "candidate" and name != "truedat.exe":
            require(hashes[name] == manifest["packages"]["baseline"][name], "Tool mismatch " + name)
    manifest["packages"][label] = hashes
    return package / "truedat.exe"

def run(exe, name, args, expected=0, stop=False):
    cwd = root / name
    cwd.mkdir()
    env = {k:v for k,v in os.environ.items() if not k.upper().startswith(
        ("TRUEDAT_", "COR_", "CORECLR_", "COMPLUS_", "DOTNET_DIAGNOSTIC", "DOTNET_STARTUP",
         "DOTNET_ENABLE", "DOTNET_PROF", "DOTNET_EVENT", "DOTNET_BUNDLE", "FFREPORT"))}
    for key in ("TEMP", "TMP", "APPDATA", "LOCALAPPDATA", "USERPROFILE", "DOTNET_CLI_HOME"):
        folder = cwd / key
        folder.mkdir()
        env[key] = str(folder)
    stage = cwd / "stage"
    stage.mkdir()
    command = list(map(str, [exe, "--no-config", "--stage-dir", stage, "--allow-sleep", *args]))
    progress = cwd / "progress.json"
    if "--file-list" in args:
        command += ["--progress", str(progress), "--control", str(cwd / "control")]
    item = dict(name=name, command=command, cwd=str(cwd), expected=expected)
    manifest["commands"].append(item)
    save(root / "manifest.json", manifest)
    start = time.monotonic()
    with (cwd / "log.txt").open("wb") as log:
        child = subprocess.Popen(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                                 stdout=log, stderr=subprocess.STDOUT)
        if stop:
            while child.poll() is None and time.monotonic() - start < 120:
                try:
                    if read(progress)["done"] > 0:
                        (cwd / "control").write_text("stop", encoding="ascii")
                        break
                except (OSError, json.JSONDecodeError):
                    pass
                time.sleep(.03)
        item["exit"] = child.wait(timeout=600)
    item["wallMs"] = round((time.monotonic() - start) * 1000, 2)
    require(item["exit"] == expected, f"{name} exited {item['exit']}, expected {expected}. See {cwd / 'log.txt'}")
    if stop:
        require(read(progress)["state"] == "stopped", "Saved stop was not observed")

# Only these generated fields may vary. Preserve NULL vs present and SQLite type.
volatile = {
    "schema_version": {"applied_utc", "truedat_version"},
    "machine": {"created_utc"}, "library_root": {"created_utc"},
    "file_entity": {"created_utc", "media_type_utc"},
    "identity_facet": {"first_seen_utc", "last_seen_utc"},
    "track_location": {"last_seen_utc"},
    "track_duration": {"updated_utc"},
    "run": {"started_utc", "duration_ms", "tool_version"},
    "track_content": {"updated_utc"}, "track_copy": {"updated_utc", "tags_read_utc", "analysisDuration"},
    "edge": {"updated_utc"}, "verdict": {"updated_utc"}, "tag_copy": {"facts_updated_utc"}
}

def typed(value, generated=False):
    if value is None:
        return ["null", None]
    kind = {int:"integer", float:"real", str:"text", bytes:"blob"}[type(value)]
    if generated:
        return [kind, "<generated>"]
    if kind == "blob":
        value = value.hex()
    elif kind == "real":
        value = value.hex()   # Binary64, including the sign of zero.
    return [kind, value]

def database(folder, catalog):
    tables = {}
    with closing(sqlite3.connect((folder / dbfile).as_uri() + "?mode=ro", uri=True)) as db:
        require(db.execute("pragma integrity_check").fetchall() == [("ok",)], "SQLite integrity")
        require(not db.execute("pragma foreign_key_check").fetchall(), "Broken SQLite reference")
        meta = dict(db.execute("select key,value from store_meta"))
        require(int(meta["generation"]) == catalog["origin"]["generation"], "Store generation")
        require(meta["machine_id"] == catalog["origin"]["machineId"], "Catalog machine binding")
        require(db.execute("select max(version) from schema_version").fetchone() == (8,), "Schema drift")
        hashes = dict(db.execute("""select display_path, audioStreamSha256 from track_location
            join track_content using(entity_id) where state='present'"""))
        require(hashes == {p:t["audioStreamSha256"] for p,t in catalog["tracks"].items()}, "Store identities")
        # Map fresh entity UUIDs by the location they own, including every dependent reference.
        ids = {v:"entity:" + k for k,v in db.execute(
            "select min(display_path),entity_id from track_location group by entity_id")}
        ids[meta["machine_id"]] = "machine"
        schema = db.execute("""select type,name,sql from sqlite_schema
            where name not glob 'sqlite_*' order by type,name""").fetchall()
        for obj, table, sql in schema:
            if obj != "table":
                continue
            cur = db.execute('select * from "' + table.replace('"','""') + '"')
            rows = []
            for raw in cur:
                row = dict(zip((col[0] for col in cur.description),raw))
                for col, value in list(row.items()):
                    generated = col in volatile.get(table, ())
                    if table == "store_meta" and col == "value":
                        generated = raw[0] in ("created_utc", "change_epoch")
                    if (col in ("machine_id", "entity_id", "merged_into")
                        or (table, col) in (("machine","id"), ("file_entity","id"), ("store_meta","value"))):
                        value = ids.get(value, value)
                    # ScanSink appends its UTC start time to both sources. Keep the
                    # host and scan/cache prefix, including any change to them.
                    if table in ("run", "identity_facet") and col == "source" and isinstance(value, str):
                        value = re.sub(r"^((?:scan-cache:)?scan:[^@\r\n]+)@\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{7}Z\Z",
                                       r"\1@<timestamp>", value)
                    row[col] = typed(value, generated)
                rows.append(row)
            tables[table] = sorted(rows, key=lambda r: json.dumps(r))
        # SQLite retains checkout line endings in the embedded SQL definitions.
        # Compare the definitions in full. Never normalize text in the data rows.
        tables["schema"] = [(kind,name,sql.replace("\r\n","\n") if sql else sql)
                            for kind,name,sql in schema]
    return tables

def sidecar(raw, catalog, serialized):
    require(hashlib.sha256(raw).hexdigest() == catalog["origin"]["sidecarSha256"], "Sidecar SHA binding")
    n = catalog["trackCount"]
    require(struct.unpack_from("<4s4I",raw) == (b"MBXS",4,n,24,12), "Sidecar header")
    def strings(offset, count):
        values = []
        for _ in range(count):
            size, = struct.unpack_from("<H",raw,offset)
            offset += 2
            values.append(raw[offset:offset+size].decode())
            offset += size
        return values, offset
    genres, begin = strings(24, struct.unpack_from("<I",raw,20)[0])
    chroma = begin + n * 186
    smfm = chroma + n * 96
    paths, end = strings(smfm + n * 48, n)
    require(end == len(raw) and sorted(paths) == sorted(catalog["tracks"]), "Sidecar paths")
    rows = {}
    for i, path in enumerate(paths):
        rec = raw[begin+i*186:begin+(i+1)*186]
        offset, size = struct.unpack_from("<qI",rec,121)
        track = catalog["tracks"][path]
        require(rec[133:165].hex() == track["audioStreamSha256"], "Sidecar identity " + path)
        if offset or size:
            require(offset >= 0 and size > 0 and json.loads(serialized[offset:offset+size]) == track,
                    "Bad sidecar seek entry " + path)
        # Compare every record bit except validated byte spans into JSON with variable telemetry.
        rows[path] = [(rec[:121]+rec[133:]).hex(), bool(size),
                      raw[chroma+i*96:chroma+(i+1)*96].hex(), raw[smfm+i*48:smfm+(i+1)*48].hex()]
    return dict(genres=genres, order=paths, records=rows)

def companion(edges, generation):
    require(edges["origin"]["generation"] == generation, "Companion generation binding")
    require(edges["contract"] == "mbxedges.v1" and edges["trackCount"] == len(edges["tracks"]),
            "Companion contract")

def capture(folder, name, expected, needArrays=True):
    rec = read(folder / receipt)
    export = rec["export"]
    generation = rec["store"]["generation"]
    require(rec["exitCode"] == 0 and export["performed"] and export["generation"] == generation,
            name + " publication")
    for key, file in files.items():
        part = export[key]
        path = folder / file
        require(Path(part["path"]) == path and part["bytes"] == path.stat().st_size
                and part["sha256"] == digest(path), name + " " + key + " receipt")
    target = root / name
    for file in (*files.values(), receipt):
        shutil.copy2(folder / file, target / file)
    raw = (folder / files["catalog"]).read_bytes()
    cat = json.loads(raw)
    edges = read(folder / files["companion"])
    origin = cat["origin"]
    require(cat["contract"] == "mbxmoods.v2" and cat["trackCount"] == len(cat["tracks"]) == expected
            and origin["generation"] == generation and origin["storeSchema"] == 8, name + " catalog")
    companion(edges, generation)
    decoded = sidecar((folder / files["sidecar"]).read_bytes(), cat, raw)
    tables = database(folder, cat)
    if needArrays:
        for table in ("tag_copy", "track_duration"):
            require(len(tables[table]) == expected, name + " missing " + table)
        require(tables["edge"] and any(r["arrays"][0] == "blob" for r in tables["edge"]), "Missing edge arrays")
        require(all(r["chromaFold"] == ["integer",6] for r in tables["track_content"]), "Chroma fold")
    manifest["captures"][name] = dict(generation=generation, count=expected, export=export,
                                      version=cat["generatedBy"], schema=origin["storeSchema"],
                                      list=rec.get("list"), outcome=rec["outcome"])
    # Exact serialized JSON including numeric spelling, field order and escaping. Mask the
    # named header values and per-track timing only after validating the bound artifacts.
    header, sep, tracks = raw.partition(b'"tracks":')
    require(sep, "Missing tracks object")
    for key in ("generatedAt", "generatedBy", "machineId", "truedat", "exportedAt", "sidecarSha256"):
        header = re.sub(rb'("' + key.encode() + rb'":)"[^"]*"', rb'\1"<generated>"', header)
    # ConcurrentDictionary enumeration order varies per process. Keep every encoded
    # property and value byte, including track key escaping, keyed by the decoded path.
    entries = {}
    decoder = json.JSONDecoder()
    text = tracks.decode()
    pos = 1
    for path in cat["tracks"]:
        key, start = decoder.raw_decode(text, pos)
        require(key == path and text[start] == ":", "Track key mismatch")
        _, end = decoder.raw_decode(text, start + 1)
        entries[key] = re.sub(r'("analysisDuration":)[\d.eE+-]+', r'\1<duration>', text[pos:end])
        pos = end + 1
    require(text[pos-1:] == "}}", "Unexpected trailing catalog properties")
    edgeRaw = (folder / files["companion"]).read_bytes()
    edgeRaw = re.sub(rb'("generatedUtc":)"[^"]*"', rb'\1"<time>"', edgeRaw, count=1)
    return dict(sqlite=tables, header=header.decode(), catalog=entries, companion=edgeRaw.decode(),
                sidecar=decoded, generation=generation)

def differences(left, right, path=""):
    if type(left) is type(right) and isinstance(left, dict):
        for key in sorted(set(left) | set(right)):
            label = path + "/" + key
            if key not in left or key not in right:
                yield label + " missing from one result"
            else:
                yield from differences(left[key], right[key], label)
    elif type(left) is type(right) and isinstance(left, list):
        if len(left) != len(right):
            yield f"{path} row count {len(left)} vs {len(right)}"
        for i, (x, y) in enumerate(zip(left,right)):
            yield from differences(x, y, f"{path}[{i}]")
    elif type(left) is not type(right) or left != right:
        a, b = repr(left), repr(right)
        start = max(0, next((i for i,(x,y) in enumerate(zip(a,b)) if x != y),0) - 30)
        yield f"{path} {a[start:start+90]} vs {b[start:start+90]}"

def compare(label, before, after):
    changes = list(differences(before, after))
    manifest["comparisons"][label] = dict(count=len(changes), first=changes[:20])
    if changes:
        save(root / (label + "-differences.json"), changes)
        manifest["failures"].append(f"{label} found {len(changes)} differences")

def controls(snapshot, folder):
    # Exercise the same comparison used for real scans, changing one value at a time.
    controls = manifest["negativeControls"] = {}
    original = snapshot["sqlite"]["track_content"][0]
    blob = bytearray.fromhex(original["hpcp12"][1])
    blob[0] ^= 1
    for col, replacement in {
        "audioStreamSha256":typed("0"*64), "bpm":typed(original["bpm"][1]+1),
        "chromaFold":typed(5), "spectralCentroid":typed(float(original["spectralCentroid"][1])),
        "hpcp12":typed(bytes(blob))
    }.items():
        changed = copy.deepcopy(snapshot)
        changed["sqlite"]["track_content"][0][col] = replacement
        controls[col] = next(differences(snapshot, changed), None)
    # One millisecond of container duration drift matters independently in the
    # store and in fingerprint.v1. Only analysisDuration is elapsed scan time.
    changed = copy.deepcopy(snapshot)
    changed["sqlite"]["track_copy"][0]["fingerprint_v1_durationMs"][1] += 1
    controls["fingerprint_v1_durationMs"] = next(differences(snapshot, changed), None)
    changed = copy.deepcopy(snapshot)
    path = next(iter(changed["catalog"]))
    changed["catalog"][path] = re.sub(r'("durationMs":)(\d+)',
                                      lambda m: m[1]+str(int(m[2])+1), changed["catalog"][path], count=1)
    controls["durationMs"] = next(differences(snapshot, changed), None)
    controls["generation"] = next(differences(snapshot, dict(snapshot, generation=snapshot["generation"]+1)), None)
    catalog = read(folder / files["catalog"])
    checks = {
        "companion":lambda: companion(read(folder / files["companion"]), snapshot["generation"]+1),
        "sidecar":lambda: sidecar((folder / files["sidecar"]).read_bytes()+b"x", catalog, None)
    }
    for key, check in checks.items():
        try:
            check()
        except ValueError as exc:
            controls[key] = str(exc)
        else:
            raise ValueError("Failed negative control " + key)
    require(all(controls.values()), "A mutation escaped detection")

def library(folder):
    folder.mkdir(exist_ok=True)
    return ["--moods",folder/files["catalog"],"--store",folder/dbfile]

def scan(exe, folder, name, paths, analyzed, exitCode=0, stop=False):
    playlist = root / (name + ".txt")
    playlist.write_text("".join(str(p)+"\n" for p in paths), encoding="utf-8")
    run(exe, name, [*library(folder),"--file-list",playlist,"--no-exclusions","--tag-capture",
                    "--edge-arrays","-p","1"], exitCode, stop)
    result = read(folder / receipt)
    tally = result["list"]
    outcome = "interrupted" if stop else "failed" if exitCode else "completed"
    require(result["exitCode"] == exitCode and result["outcome"] == outcome, name + " outcome")
    require(tally["listed"] == len(paths) and tally["failed"] == 0, name + " list coverage")
    if stop:
        require(0 < tally["analyzed"] < len(paths) and tally["notExamined"] > 0, "Partial scan expected")
    else:
        require(tally["analyzed"] == analyzed and tally["current"] == len(paths)-analyzed,
                name + " unexpected cache decisions " + str(tally))
    if exitCode:
        shutil.copy2(folder / receipt, root / name / receipt)
        require(not result["export"]["performed"] and any(
            msg["id"] == "publish-failed" and "--store-info" in msg["text"] for msg in result["messages"]),
            "Missing failed publication recovery guidance")
        return
    snapshot = capture(folder, name, tally["analyzed"] if stop else len(paths))
    semantics = copy.deepcopy(result)
    for field in ("startedUtc","finishedUtc","writtenUtc","workFolder"):
        semantics.pop(field)
    semantics["store"].pop("truedatVersion")
    semantics["store"].pop("path")
    semantics["list"].pop("path")
    semantics["detail"].pop("elapsedMs")
    for field in files:
        semantics["export"].pop(field)  # Validated hashes, byte sizes and paths above.
    snapshot["result"] = semantics
    return snapshot

def suite(exe, label, paths):
    folder = root / (label+"-library")
    cold = scan(exe, folder, label+"-cold", paths, len(paths))
    if label == "baseline":
        controls(cold, folder)
    warm = scan(exe, folder, label+"-warm", paths, 0)
    run(exe, label+"-verify", ["--verify",*library(folder)])
    run(exe, label+"-read", ["--store-roundtrip",folder/files["catalog"],"--store",folder/dbfile])
    require(warm["generation"] == cold["generation"], label + " cache hit advanced generation")
    require(all(digest(path) == manifest["inputs"][path.name] for path in paths), "Fixture changed")
    return cold, warm

def replacement(exe, label, paths):
    # Use two names in a separate library. Swap in different audio of the same
    # format under one name. Preserve the original fixtures and the rollback store.
    folder = root / (label+"-replacement")
    audio = root / "replacement-audio"
    audio.mkdir(exist_ok=True)
    first, substitute = next((p,q) for p in paths for q in paths if p != q
                             and p.suffix.lower() == q.suffix.lower())
    second = next(p for p in paths if p not in (first,substitute))
    pair = [audio / first.name, audio / second.name]
    for source, dest in zip((first,second),pair):
        shutil.copy2(source,dest)
    seed = scan(exe, folder, label+"-original", pair, 2)
    shutil.copy2(substitute,pair[0])
    timestamp = first.stat().st_mtime_ns - 10_000_000_000
    os.utime(pair[0], ns=(timestamp,timestamp))
    changed = scan(exe, folder, label+"-changed", pair, 1)
    repeat = scan(exe, folder, label+"-repeat", pair, 0)
    require(seed["generation"] + 1 == changed["generation"] == repeat["generation"],
            label + " generation after replacing one track")
    before = read(root / (label+"-original") / files["catalog"])["tracks"]
    after = read(root / (label+"-changed") / files["catalog"])["tracks"]
    changed_keys = [key for key in before if before[key]["audioStreamSha256"] != after[key]["audioStreamSha256"]]
    require(changed_keys == [str(pair[0])], label + " changed track identity")
    return changed, repeat

def rollback(old, new, paths, frozen):
    source = root / "baseline-library"
    folder = root / "rollback"
    opts = library(folder)
    # SQLite backup also copies committed WAL pages. Never clone just the main file.
    with closing(sqlite3.connect((source/dbfile).as_uri()+"?mode=ro",uri=True)) as db:
        with closing(sqlite3.connect(folder/dbfile)) as backup:
            db.backup(backup)
    for file in files.values():
        shutil.copy2(source/file, folder/file)
    upgraded = scan(new, folder, "upgrade", paths, 0)
    reverted = scan(old, folder, "revert", paths, 0)
    for label, state in (("upgrade",upgraded),("revert",reverted)):
        keys = ("generation","catalog","sidecar","companion")
        compare(label, {k:frozen[k] for k in keys}, {k:state[k] for k in keys})
    archive = root / "snapshot.zip"
    run(new, "snapshot", ["--snapshot",archive,*opts])
    manifest["snapshotSha256"] = digest(archive)
    run(old, "restore", ["--restore",archive,*opts])
    restored = capture(folder, "restore", len(paths))
    require(restored["generation"] > reverted["generation"], "Restore did not advance generation")
    compare("restored-tracks", frozen["catalog"], restored["catalog"])
    imported = root / "imported"
    imported.mkdir()
    catalog = imported / files["catalog"]
    shutil.copy2(folder/files["catalog"], catalog)
    run(new, "import", ["--store-import",catalog,"--store",imported/dbfile])
    run(old, "read-import", ["--store-roundtrip",catalog,"--store",imported/dbfile])

def recovery(old, new, paths):
    folder = root / "stop-library"
    partial = scan(new, folder, "stop", paths, None, stop=True)
    scan(old, folder, "resume", paths, len(paths)-len(partial["catalog"]))
    folder = root / "locked"
    scan(old, folder, "seed", paths[:1], 1)
    catalog = folder / files["catalog"]
    before = digest(catalog)
    with catalog.open("rb"):
        scan(new, folder, "locked-write", paths[:2], 1, 5)
    require(digest(catalog) == before, "Locked catalog changed")
    run(new, "info", ["--store-info",*library(folder)])
    require(read(folder / "store-info.json")["state"]["files"] == "behind", "Recovery state")
    scan(old, folder, "republish", paths[:2], 0)

def main():
    require(sys.version_info >= (3,11), "Python 3.11 or later required for tests")
    require(not root.is_relative_to(fixtures), "Evidence must be separate from inputs")
    require(all(p.drive and not p.drive.startswith("\\") for p in (root,fixtures)), "Local paths only")
    if shutil.which("dotnet"):
        for arg in ("--list-sdks","--list-runtimes"):
            manifest[arg[2:]] = subprocess.check_output(["dotnet",arg], text=True).splitlines()
    if not context["sourceSha"] or not context["sourceDirty"]:
        manifest["failures"].append("Missing checkout metadata. Provide -SourceSha and -SourceDirty.")
    audio = root / "audio"
    audio.mkdir()
    paths = []
    for path in sorted(fixtures.iterdir()):
        if path.is_file() and path.suffix.lower() in (".flac",".mp3"):
            dest = audio / path.name
            shutil.copy2(path,dest)
            require(digest(path) == digest(dest), "Input copy mismatch")
            paths.append(dest)
    require(len(paths) >= 4, "Need four or more distinct synthetic tracks")
    manifest["inputs"] = {p.name:digest(p) for p in paths}
    old = prepare("baseline")
    new = prepare("candidate") if context["candidate"] else None
    frozen = suite(old, "baseline", paths)
    edits = replacement(old, "baseline", paths)
    if new:
        trial = suite(new, "candidate", paths)
        compare("cold", frozen[0], trial[0])
        compare("warm", frozen[1], trial[1])
        modified = replacement(new, "candidate", paths)
        compare("changed", edits[0], modified[0])
        compare("repeat", edits[1], modified[1])
        rollback(old, new, paths, frozen[1])
    recovery(old, new or old, paths)
    require(all(digest(p) == manifest["inputs"][p.name] for p in paths), "Fixture changed")

require(not root.exists() or not any(root.iterdir()), "Evidence directory must be fresh")
root.mkdir(parents=True, exist_ok=True)
try:
    main()
except Exception as exc:
    manifest["failures"].append(str(exc))
    raise
finally:
    save(root / "manifest.json", manifest)
    print(root / "manifest.json")
if manifest["failures"]:
    sys.exit("\n".join(manifest["failures"]))
'@ | & $PythonExe -I -B - $payload
if ($LASTEXITCODE -ne 0) { throw "Migration checks failed. Inspect $EvidenceDirectory\manifest.json." }
