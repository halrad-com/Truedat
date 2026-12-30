# Truedat Backlog

Open work only. Shipped items live in `CHANGELOG.md`.

## Queued work — next sprint

1. **diffycat — cross-copy library reconcile** (spec-ready). Answer "what is actually
   different between several mirror copies of a library" whose counts disagree
   (filesystem vs MusicBee vs iTunes XML vs `mbxmoods.json`). Read-only `--inventory` +
   `--reconcile`: a single ledger that explains every count gap, filesystem-anchored
   (canonical relpath + `audioStreamSha256`), an audio-identity + SMFM drift explainer
   (audio-identical metadata drift → transplant, SMFM outranks tags; vs real audio
   divergence), and a `reconcile-decisions.json` (exclude-file idiom) that converges the
   ledger to zero. Sync stays **outside** the binary (robocopy + SMFM transplant), proven by
   re-reconcile-to-zero. Guardrail: single ledger, offline/static files, no DB/federation.
   L0 filesystem + drift explainer = MVP; L1 tag-content diff deferred.

2. **Tier 1 detection — spectral-ceiling + cliff detector** (`prov: up44` / `lossy`).
   The one new measurement that closes both the 44.1→48k upsample gap and the
   lossy-laundering gap (lossy history inside a lossless container). Accumulate mean mag²
   per FFT bin across windows (reusing the `CreateHfAnalysis` loop), measure where the
   spectrum ends (**ceiling**) and how sharply (**cliff**): resampler and codec anti-alias
   filters are near-brickwall, naturally dark music rolls off gradually — the steepness gate
   is what answers the false-positive failure that killed Signal D. Must run on lossless at
   ANY rate/depth (44.1k FLAC is *the* laundering container and is exactly where HF analysis
   refuses today). Honest `unknown` expected on streaming-derived 48k material. The `prov`
   code plumbing shipped in v0.5.4.8-RC1 and is waiting for these codes. Not yet approved
   to build.

   **Two more discriminators, both content-independent** — ceiling position
   alone condemns dark masters:
   - **What lies above the ceiling.** Real recordings carry a noise floor to Nyquist
     (dither, ADC, hiss); decoded lossy audio has a dead band. A quiet ambient master still
     has its floor — the difference a rolloff reading cannot see.
   - **Whether the ceiling holds still.** A master's HF extent tracks the music; an imposed
     lowpass sits at one frequency every frame. Needs per-frame edge statistics, not the
     per-bin mean the current loop accumulates — plan the loop for it up front.

   Motivation: a forum report of ambient CD rips flagged as lossy transcodes by
   rolloff-based tooling — the false positive this must not reproduce. The rate gate made
   the 44.1 hole explicit, so this is the only thing that will ever cover a
   16/44.1 or 24/44.1 lossless file.

3. **v4 `.mbxs` fixture for the hub** (chore, small). Generate a small synthetic v4
   sidecar (186-byte records) and a matching mini-catalog, so the hub's v4 reader can be
   tested against a known-good file. The hub's next step after that is booting from the
   sidecar alone. No such fixture is in the repo; the writer's round-trip self-tests do not
   replace it.

## Newer open work — priority not assigned

These items do not change the next-sprint queue above, and none is approved to build.

- **Choosing among several MusicBee libraries.** Discovery walks up from the executable,
  checks each `Library` folder, finds library folders by their `MusicBeeLibrarySettings.ini`,
  and then looks in `%APPDATA%\MusicBee`. `--paths` reports what it chose and which step
  chose it. Still open: when more than one library is found, which one MusicBee has active
  and which it only remembers, and what to do with a library that has no XML export yet.
  Keep the XML as the membership source and write output beside the chosen XML; folder
  scanning was rejected as a substitute. Needs an assessment and a proposed design before
  any code. Sharing the resolver with the hub is a cross-repo contract decision.
- **Explicit clearing of stored observations** (**needs a design decision**). Distinguish
  "producer did not run" from "producer ran and found no applicable value or block" in both
  the catalog and store. The current null-preservation rule can
  retain old HF/bitUsage values after a not-applicable measurement, or SMFM after its reader
  observes that the block is gone. The authenticity case can repeat analysis when
  `--refresh-authenticity` is requested. An explicit observed-absence signal needs a decision;
  changing only the catalog would let the store publish the old value again. Preserve the
  existing rule that absent/null arrivals do not clear values until that decision is made.
- **Mood ground truth and valence fitting** (proposal). Use stored features for
  already-labeled tracks, evaluate a refit, and expand annotation toward the proposed
  approximately 900-track target. Pipeline-diversity corpus work is a separate proposal;
  more audio alone does not supply mood labels. **Not approved to build or to download
  data.** Acceptance criteria and training-data licensing must be decided before acquiring
  more data.
- **Track DNA — compact whole-track descriptor timeline** (idea). Extend the existing
  packed edge-descriptor approach across the track. **Not approved; no producer-version
  bump either.** If approved, first measure binary whole-track frame output time and
  memory. Descriptor set, pooling rate, compression, and
  runtime versus training capture remain undecided. Any eventual capture stays opt-in,
  sticky per track, and removable only through explicit discard with `--dry-run`.
- **Extractor access violation on an MP3 whose channel count changes.** The loader sets up
  its sample converter once, for the channels the stream starts with. A mono frame inside a
  stereo MP3 makes the converter read a second channel that is not there, and the extractor
  exits with `0xC0000005`. Every build from `output-x64.1` on does it. A scan says that the
  extractor crashed and analyzes ffmpeg's decode instead, so it needs `ffmpeg.exe`. Wanted
  in the extractor: check each frame's channels, format and rate in `convertFrame`
  (`essentia-build/essentia-src/src/essentia/utils/audioloader_decode.h`) and set the
  converter up again when they change. That takes a new extractor build, `output-x64.12`.
  The fault was there in the first build, so this corrects the original code and is not a
  regression.
- **Join targets and forms for tag identifiers.** The tag name map ships as
  `truedat-tag-names.json` (`Truedat/TagMap.cs`). It gives each field's on-disk spellings,
  its key, its type and level, and whether it repeats. It does not say which keys are
  identifiers into an external reference database (MusicBrainz, Discogs), which table and
  column they join, or **in what form**. An MBID is lower-case and hyphenated. An ISRC is
  twelve upper-case characters with no hyphens. A join against the wrong form returns
  nothing and reports nothing. Wanted: the join target and form for each identifier key,
  and the normalization rule for each. Open decision: normalize on write or on read.
  Writing the value as the tag carried it and normalizing at the join keeps the fact
  faithful, but then every reader must know the rule, which is the argument for publishing
  it. **A field added later takes its spellings from the tagger's own published
  documentation, never from what one library happens to hold.**
- **Song breaks inside a one-file live recording** (study first; **not approved to build**).
  A session or concert kept as one file often carries a set list in its Comment with song
  names and no times. The hub shows a set list only when every line has a start time, so
  these files get no badge, no song list and no per-song seek. Wanted: start times found
  from the audio. This is a new measurement, not an extension of the silent-file check: the
  gap between live songs is usually applause, talk or tuning, and songs that roll together
  have no gap at all.
  **Start with a study of known patterns.** Files whose Comment already carries timed lines
  give real break positions. Look at the audio around each one (loudness, applause or
  speech, spectral spread, key and tempo on each side), sort the breaks by kind (applause,
  talk, straight segue), and compare against non-breaks inside songs such as quiet bridges.
  Choose a method from what the patterns show.
  Constraints already settled: the method listens to the one recording only. Studio
  versions, other performances and expected song lengths are not references, because live
  takes vary in length, tempo, key and arrangement. The Comment's song count is a check and
  never a quota: when the breaks found match the songs listed, pair them; when they do not,
  report what was found and claim no more, since forcing the count mislabels every later
  song. Rolled-together songs may stay one group. A wrong result must be correctable by
  hand. The one-file full concert is the hard case.
  Open: who supplies the song count (the hub passes it, or the Comment is read here), where
  the times are stored and how the hub reads them, and whether a pretrained sound
  classifier (a new dependency) is needed or existing measurements are enough.

- **Retiring a config key without breaking existing files** (option plan; **not approved to
  build**). `no-smfm` and `smfm` both exist because the default moved: the suppressor came first,
  when SMFM was read on every scan, and the positive switch arrived when the read was parked dark.
  A suppressor cannot turn something on, so the pair was unavoidable at the time. What `no-smfm`
  still does is thin: override a config that sets `smfm true` for one run. The CLI flag earns its
  place; the settable key barely does.
  The config loader has no concept for retiring a key. `TruedatConfig.ReadInto` has two outcomes
  per key — known, or an error that refuses the whole run — so simply deleting `no-smfm` from the
  settings table would make every config file carrying it fail to load. There is no
  accepted-but-translated tier and no accepted-but-ignored tier. The nearest precedent is one layer
  up, in the catalog: the superseded `audioMd5` / `chromaprint` / `chromaprintDuration` keys are
  ignored on read and stripped by `--migrate`.
  The option: read `no-smfm: true` as `smfm: false`, drop the key from the settings table, and let
  an old file keep loading through the translation. It is a net deletion —
  `DropConfigArgsOverriddenBy` exists only because the parser cannot make a typed `--smfm` beat a
  config `no-smfm`, and once the config contributes `smfm false` it emits no argument at all, so
  the typed flag wins on its own and that helper and its self-test go away.
  Two rules to settle first. A file carrying both keys must resolve to off, which needs an explicit
  precedence in the translation rather than whichever key the file lists last. And the translation
  belongs in memory, not on disk: the loader's refusal path already rules that a config is never
  repaired or rewritten, and a load-time rewrite would write to the file on every run.
  Open: whether to hard-code the one translation in the reader (about six lines) or add a general
  retired-key tier to the settings table, which costs a field and a hook and covers the next
  `no-X` key folded the same way. Today the facility would have exactly one user.

## Extractor length limit by build (parked)

Truedat detects which extractor build it runs. The scan header names it, and an older or
unknown build says to update. It does not check `--max-duration` against that build's
length limit. The `.1` build fails at about 12,172 s (ChordsDetection's small buffer); later
builds reach about 48,695 s. With `--max-duration` defaulting to 48000, a machine still on
`.1` sends long tracks to a binary that fails on them (per-track FAILED, sticky in the
errors CSV).

Open: keep a length limit for each known build, print it in the scan header, and warn or
cap when the effective `--max-duration` is above it. An unknown build trusts the flag. An
explicit `--max-duration` always wins.

Parked; not approved to build.

## Compressed live catalog — stretch

The backup/snapshot half shipped (`CatalogArchive`, compressed rotated backups,
`--snapshot`, `--restore`). The live-catalog half is unbuilt.

**It is mutually exclusive with MBXHub's catalog span index.** The hub boots
its mood cache from a byte-offset index into the live catalog (`CatalogSpanIndex`): ~20 bytes
per track, seeking one record on demand. You cannot seek to an arbitrary byte in a DEFLATE
stream, so compressing the live file does not degrade that index — it deletes it, and hands
the hub back the whole-catalog memory cost this stretch was never meant to touch. The gate is
therefore a **trade, not a permission**: taking it means first replacing the span index with
something that survives compression (a per-record-framed container, or spans as decompressed
offsets plus a framing index). Recorded on the MBXHub side too.

If it is ever taken, the hub's consumer-side constraints stand:

1. **All consumers, not just the hub** — the AutoQ model tooling reads `mbxmoods.json`
   directly and would break silently at the next retrain.
2. **Sniff must tolerate BOM + leading whitespace** — `PK` → ZIP, `1F 8B` → gz, else skip
   optional BOM/whitespace and expect `{`.
3. **Decompress as a Stream, not a string/byte[]** — the hub parses with a streaming
   `Utf8JsonReader` inside MusicBee's process; a decompress-to-string trades the disk win
   for a multi-hundred-MB allocation spike.
4. **Atomicity becomes load-bearing** — a truncated ZIP fails at the container layer with no
   partial-data fallback, worse than a half-written plain JSON.

Delta archives, Zstandard and Brotli remain outside this proposal.

## Verify checkpoints (approach B) — unbuilt, unauthorized

Per-entry `lastVerified` timestamps so verify auto-resumes over the un-verified remainder
without manual sharding. Its costs stand: it changes the locked schema and makes *plain*
verify a writer (saving the whole catalog to record timestamps), turning a read-only audit
into a full write. `--chunk M/N` on `--verify` (shipped) covers the driving case;
only revisit this if manual sharding proves too clumsy in the field.

## Scan policy — next items

- **`speech` as a fourth exclusion rule kind.** `{"kind":"speech","action":"exclude"}` beside
  `folder`/`genre`/`file`, parsed and matched by `ExclusionSet`, merged through the existing
  `--apply-exclusions`, under the same include-always-wins layering. **The constraint is the
  design:** exclusions are evaluated against the XML work list *before* analysis, but
  `speechLikely` derives from features that exist only *after* it — so a speech rule cannot
  gate a track nobody has analysed. Honest semantics are **analyse once, classify, excluded
  thereafter**: the rule set and the catalog co-evolve and the work shrinks every pass.
  Rejected alternative: gating on a cheap pre-analysis proxy (duration + codec) — that is a
  heuristic deciding, which is exactly what the Heuristics → Evidence arc removed.
- **`--log [path]`** — tee console output to a file *without* `--audit`'s per-track verbosity.
  A scan saves its end-of-scan summary beside the catalog by default (config `scan-summary`).
  The rest of a run's output is kept only by `--audit`, which couples "persist my output" to
  "tell me about every skipped track". `TeeWriter` and the plumbing already exist; `--audit`
  would become "verbose, implies `--log`".
- **`--apply-exclusions` concurrency.** The write is atomic and takes a cross-process lock, so
  truedat cannot lose another truedat's rules; nothing can serialise it against a text editor
  saving over the file, and the `.bak` remains the recovery path. Recorded so the gap is known
  rather than assumed closed.

## Speech → transcription

`speechLikely` classifies a **genus** — audiobook, comedy, lecture, news, interview and
talk-dominant are one class — and deliberately does not attempt the species, because
podcast-vs-audiobook is provenance and provenance is not in the audio. **There will be no
`podcastLikely` verdict** (see `.claude/skills/truedat-exclusions/SKILL.md`).

Transcription is the direction detection points at. Not started, and it changes the tuning
question: today the thresholds favour precision because a `"yes"` once drove a destructive
prune. As a *transcription selector* the cost matrix inverts — a false positive wastes one
transcode, a false negative means a recording is never transcribed — so the gates want
loosening, but deliberately: a method-tag bump against a labelled set, not drift. Binding
constraints: offline-first (never cloud ASR) and the three-tier Python rule, so it ships as an
opt-in sibling tool on the `vam-tools/` / `smfm-tools/` precedent, never a runtime dependency
of the scanner. Segment-level speech/music boundaries would need real extraction — i.e. a
rescan — unlike the write-time verdict.

## Duplicate review — make it great

Detection, keeper recommendation, the offline interactive page, the folder-pair rollup and the
`--manifest` companion all shipped (5.3.9). Remaining:

- **Triage speed:** keyboard nav; reviewed-state + "unreviewed only" filter with progress;
  search box; sort by reclaimable space; per-group and running wasted-space totals.
- **Keeper signals:** prefer the in-library copy and higher playcount / rating; prefer
  canonical folder structure over `download/` / `tmp/`; configurable keeper order; flag
  ambiguous keepers.
- **Detection quality:** similarity/confidence score on probable groups; split strong-vs-loose
  probable; guard against live-vs-studio false pairs (duration/dynamics delta); whole-album
  duplicate rollup.
- **Safety:** pre-build dry-run summary (what the `.m3u8` will contain + size); keeper
  exists-on-disk check; cross-group safety (a keeper is never a loser elsewhere).
- **SMFM:** show channel/GBPM; flag groups where no copy carries SMFM.
- **A higher bitrate made from a lower one:** of two lossy copies the keeper is the one with
  the higher bitrate (`DuplicateRanking.Compare`). A file encoded again at a higher bitrate from
  a lower-bitrate source wins that rule and is the worse copy. The ranking checks a false hi-res
  claim before depth and sample rate, and has no such check before bitrate. To find out: can
  the source's bitrate be told from the file (the lowpass a stored encoder tag names, where the
  measured high-frequency content stops against what the claimed bitrate would keep, the
  transcode verdict)? If it can, the suspect copy ranks below a clean one and its row shows why.
  If the evidence is weak the bitrate rule stands. A chain can cross codecs: a WMA made into a
  lower-bitrate MP3, and that MP3 into a higher-bitrate file. Each step may drop the encoder
  tag of the one before, and the transcode check reads MP3 and AAC only, so a WMA at either
  end of a chain is not looked at today. The second-encode gaps under
  "Authenticity — remaining detection gaps" bound what is possible here.

## Cross-encode duplicate precision — segmented MFCC

`--duplicates`' probable tier quantizes the stored *aggregate* (mean) MFCC, so two different
songs sharing mean timbre, length, key and tempo can collide: great recall, imperfect
precision, hence review-and-confirm rather than blind delete. The precision fix is **segmented
MFCC** — N equal-*fraction* segments (~8 → 104 numbers, vs chromaprint's thousands) —
recovering chromaprint's temporal discrimination at a fraction of the size, alignment-tolerant.
It needs a new extraction and a nullable schema field (`mfccSegments`), so it is the upgrade
path only if cross-encode dedup goes first-class.

Facts that drive the design, so they are not re-derived: MFCC comes from decoded PCM, so
lossless↔lossless transcodes produce identical features and are **invisible to
`audioStreamSha256`** (which hashes the compressed bytes) — the real win unique to a feature
hash. Lossy transcodes shift MFCC slightly; quantization absorbs that, and its granularity is
the precision/recall knob. Never hash the authenticity/HF/`bitUsage`/loudness fields — those
are designed to differ between a lossless file and its lossy copy.

## Authenticity — remaining detection gaps

Phases 1–5 shipped; current method tag `truedat-v1-fft-rategate-2026-08-28`, scorecard 23/23
hi-res and 21/23 transcode on corpus-1. What is left, roughly by value/cost:

1. **Encoder string whitelist/blacklist** (helps LP rips, EAC, dBpoweramp).
2. **ML weight tuning spike** — once enough hand-reviewed tracks accumulate (~200+ per
   question), run a logistic regression against the verdict-input features and use the learned
   coefficients as **better starting thresholds for the explicit voter**. Keep the explicit
   voting algorithm (debuggable, tunable, no retraining loop); same output schema, no consumer
   change. Full ML inference in production stays deferred — the explicit voter is the
   labeled-data accumulator first.
3. **AAC ESDS-box encoder fingerprint** — the MP3 LAME-tag equivalent for AAC/M4A.
4. **LAME→LAME re-encode chain detection** — the remaining transcode gap: a second LAME encode
   rewrites the Xing tag and masks the source, so both chain cases verdict "no".
5. **`hfSpectralStructure.imagingSymmetry` is emitted but unused in the vote** — Lanczos
   suppression neutralized it on corpus-1; kept for future-corpus tuning.

### Detection challenges that must inform any new signal

| Case | Why naive detectors fail | What is needed |
|---|---|---|
| **False positive on CDDA / "Fakin the Funk"-style rips** | Naive spectral rolloff sees the ~15 kHz ceiling and flags it, ignoring that the rip is genuinely from a low-HF source (pre-1985 recording, dark master) | LAME-tag absence on a non-Xing MP3 **plus** rolloff, never either alone. A genuine rip with a real LAME tag and `lowpassHz: 19500` must not be flagged because the *music* lacks 16 kHz content. |
| **False negative on 320→320 transcode** | The second encoder preserves the first's lowpass character; spectral evidence is gone | Encoder fingerprint is the only handle — original 320k from LAME has `Mp3LameTag.version: "LAME3.x"`; a transcode typically has no LAME tag (ffmpeg) or a different version. Music CRC drift is a secondary tell. |
| **False negative on 128→320 transcode** | The second encoder can add HF noise above what the source had, making rolloff look wide enough | Same handle. Also: a surviving source LAME tag reading `lowpassHz: 16000` on a "320k" file is definitive regardless of spectral measurement. |
| **Genuine 16-bit FLAC with low HF** | Spectral-only detection sees a 15 kHz ceiling and calls it fake | Never apply hi-res detection below a claimed `bitDepth` of 24. The detection is about the *claim*, not generic spectral analysis. |
| **Upsampled CD with dither added** | Dither in the upsample chain restores LSB activity, defeating a naive `lowestNonZeroBit ≥ 16` | A real evasion, so detection is probabilistic: `bitUsage.bottomBitActivity` distribution (real 24-bit is more uniform) + content above 22 kHz (dither cannot fabricate it) + encoder forensics. |

Standing rules these produce: vote and weight over signals rather than a single threshold;
refuse to verdict on weak or contradictory signals (`unknown`, never a guess); gate by codec so
hi-res checks only touch claimed-lossless ≥24-bit and transcode checks only MP3/AAC; and treat
naturally-low-HF corpora as a legitimate class, not a defect.

## Mood axes still parked

| Axis | Status |
|---|---|
| **Section-aware mood** | Parked — a structural schema change (per-section arrays vs scalars), needs MBXHub-side consumer changes and a new validation corpus. |
| **VADER lyrical sentiment** | Parked indefinitely — runtime lyric fetching is off-limits under offline-first. Lyrics come only from the file: USLT/SYLT tags, or a `.lrc` file beside the track (`--lyrics-files` adds other extensions). The tag capture counts and hashes lyrics but does not keep the text. Revisit only if a lyrics-curation flow exists upstream. |

## DSD / non-PCM format support

`.dsf` / `.dff` / `.dsd` are caught cleanly at scan entry today — a row in
`mbxmoods-skipped.csv` with reason `unsupported codec: DSD`, no catalog entry and no error
row — so there are no user-visible failures. Full DSD-to-PCM support (likely an ffmpeg
`dsd2pcm` bridge) is still unbuilt and P4.

## SpeechTagSniffer's MaxId3Walk evidence ceiling

`Truedat/SpeechTagSniffer.cs` caps the ID3v2 walk at `MaxId3Walk = 128 KB`, so a marker frame
(`PCST`/`WFED`/`TGID`/`TCON`) positioned after that point is never reached. Since the
Heuristics → Evidence rewrite the sniffer no longer skips or prunes anything — informing a
human via `--preview` is its only job — so a cap that silently truncates evidence deserves a
deliberate decision rather than the accident it currently is.

Proven on a test file: an MP3 whose large `APIC` frame runs past the cap trips the
malformed-frame bailout, so any marker after it is unreachable. That file is a clean
negative, so nothing is known to be missed today, but the ceiling will bind on some future
file with large artwork ahead of a genuine marker.

Decision needed: grow the cap, skip over an oversized non-text frame instead of bailing, or
leave it. Do not change it until that is decided.

## Diagnostics: name the subject, measure the cost

Remaining scope after the implemented latency-sized parallel existence sweep, separate
`--audit-verdicts` tracing, and unified review ledger were removed from the work list.
Existing phase timing and scan summaries cover part of the instrumentation goal; identify
the remaining gaps before expanding it.

### Per-operation instrumentation

Extend the existing instrumentation so operations that can fail or be slow consistently
record their **subject** (which file), **duration**, and **outcome**. Failure attribution
then follows from the operation record: a failure is an operation whose cost ended in an
error.

### Storage profile with a stored baseline

Report per root: ops/sec (latency regime) and bytes/sec (bandwidth regime). The ratio says
which side of the sequential-vs-parallel line a phase sits on, without the user needing to
know the transport. A fixed-sample benchmark writes a baseline; later runs diff against
it, so comparing two environments is a measurement rather than two anecdotes.

### Scan-summary advice — production verification pending

The remaining check is a production case where the scan summary prescribed
`--refresh` for feature/edge gaps that `--stats` classified as errored or short, and a
refresh analyzed nothing. Later code reports review-ledger entries separately and fixes
fresh-analysis versus cache-hit accounting, but that exact production case has not been
rechecked. Verify it against the current build before treating it as a remaining code
defect or closing it. Counts that no command can act on must remain facts, not prescribed
work.
