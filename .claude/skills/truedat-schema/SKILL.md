---
name: truedat-schema
description: mbxmoods.json schema — every field group, nullability, the Essentia-derived (not backfillable) posture, SMFM, the verdict block. Read before adding, changing or cutting a catalog field.
---

## mbxmoods.json schema

One JSON object per track under `"tracks"[path]`. Fields fall into 15 core (always present), 40 extended, 15 tonal and
rhythm, and the authenticity blocks. Extended and later fields are nullable: missing means the key is omitted, never
written as `null`. README's *Feature set* section has the exact counts and how to measure them; do not keep a total here,
because a hand-kept number has nothing to check it.

**Essentia-derived fields cannot be backfilled.** The extractor's raw output is written to a temp file and deleted at
parse (`AnalyzeWithEssentiaCore`'s `finally`), so a field added later reaches an existing track only by analyzing the
audio again. Such fields are not in the re-extract canary.

- **Core** (always present): the 15 fields `WriteTrackEntry` always writes (names in `FieldPrecision` and README).
- **Extended** (nullable): the 40 extended fields (names in `FieldPrecision` and README: dynamic range, loudness envelope,
  silence rates, spectral shape, Bark/ERB/Mel band stats, rhythm and tonal scalars).
  - `ComputeCompanions` reads up to 30 seconds of native-rate, signed 32-bit mono samples from FFmpeg. A track longer than a minute starts at the quarter mark. Otherwise the window starts at zero. Both checks share a decode when their windows match.
  - `bitUsage` comes from the histogram of trailing zeros in `BitUsageTally`. It applies to FLAC, ALAC, WAV, AIFF and WavPack at 24 bits or more (`IsLosslessCodecForHiresCheck`). It can be absent on older entries, without FFmpeg or when the window contains only silence.
  - `hfEnergyRatio`, `hfEnergyMethod` and `hfSpectralStructure` come from one managed FFT pass (`CreateHfAnalysis`) at source rates above 44.1 kHz.
    `hfEnergyRatio` is the energy share above 22.05 kHz. `hfSpectralStructure` has `flatness` (Wiener entropy of the HF
    bins, 0..1; broadband = real, peaky = imaging), `peakToMean` (max/mean HF magnitude squared) and `imagingSymmetry`
    (Pearson r of the HF bins with their mirror about 22.05 kHz, -1..1; not used in the verdict). The two measurements
    carry their own method tags, `HfEnergyMethodCurrent` and `HfStructureMethodCurrent`; a stored tag that differs is stale
    to `--refresh-authenticity` (`AuthenticityStale`). The verdict has its own tag. With `bitUsage`, these are the
    fake-hi-res signals dither cannot fake.
- **Tonal and rhythm** (nullable, Essentia-derived): `keyVotes` (a block with all three key profiles `krumhansl`,
  `temperley`, `edma`, each `{key, scale, strength}`; the flat `key` / `mode` come from edma), the tempo-histogram peaks
  `bpmFirstPeak` / `bpmFirstPeakWeight` / `bpmFirstPeakSpread` / `bpmSecondPeak` / `bpmSecondPeakWeight` /
  `bpmSecondPeakSpread`, `chordsKey` / `chordsScale` / `chordsHistogram[24]` / `chordsNumberRate`, `tuningFrequency` and
  three temperament scalars, `averageLoudness`. Used by AutoQ for harmonic mixing and tempo matching.
- **Harmonic texture** (nullable, Essentia-derived):
  - `hpcp12`: 12-semitone chroma, the extractor's 36-bin `tonal.hpcp.mean` folded by `FoldHpcp36To12`. Each semitone t
    takes the three bins nearest it (3t-1, 3t, 3t+1, wrapping), because the extractor centers bin 3t on the note. Index 0
    is A at the track's own tuning. Normalized to unit max, 4 places. Null on a track with no chroma, so silence never
    fakes an all-zero vector.
  - `dynamicComplexity` (`lowlevel.dynamic_complexity`, 4 places).
  - Captured on the same pass: `thpcp12` (transposition-invariant chroma from `tonal.thpcp`, folded the same way; index 0 is the strongest
    pitch class, not necessarily the key), `beatsIntervalMean` / `Stdev` / `Min` / `Max` (seconds, from
    `rhythm.beats_position` via `BeatIntervalStats`), five frame stdevs (`spectralCentroidStdev`, `spectralEnergyStdev`,
    `dissonanceStdev`, `pitchSalienceStdev`, `hpcpEntropyStdev`), and for speech `zeroCrossingRateStdev` and
    `mfccStdev[13]` (square root of the `lowlevel.mfcc.cov` diagonal, `MfccStdevFromCov`).
  - `--refresh-features` analyzes again the entries that lack them; its gate keys on `dynamicComplexity`, which is
    always written, so one pass fills the set without looping on silent tracks.
  - AutoQ uses `hpcp12` cosine and the `dynamicComplexity` delta as preference weights beside Camelot, never as a gate,
    and null-safe.
- **Timbre arrays** (nullable, Essentia-derived): `spectralContrastCoeffs[6]` / `spectralContrastValleys[6]`
  (`lowlevel.spectral_contrast_*.mean`), `beatsLoudnessBandRatio[6]`, `gfcc[13]` (`lowlevel.gfcc.mean`).
- **The marker** (nullable int): `chromaFold`, the number of the rules this track's saved values were produced under
  (`Program.ChromaFoldCurrent`, 6). 6 = averages over the sound only, low bass in full in the loudness, tempo from
  TempoCNN's summed output (recognized extractors `.10` and `.11`); 5 = TempoCNN's `tempo` / `tempoAgreement` (extractor `.9`; read from the
  output's build id, so an older extractor's analysis carries 4; an extractor missing from the build list gives 5 at
  most, because its chroma is not corrected); 4 = `.asf` audio, AIFF and WavPack named `wma` /
  `aiff` / `wavpack` (an older entry is relabeled from `codecRaw` at read, `RelabelCodec`); 3 = beat energy and the
  energy fields at full places; 2 = the corrected chroma grouping. Absent = written before the marker existed. Set on
  every analyzed track, with or without chroma, so `--refresh-chroma` cannot loop on a silent track. Raise it whenever a
  change makes a newly analyzed track's saved values differ; never add a second marker. In the store it is
  `track_content.chromaFold`, declared with `Later(5, …)` at the end of `TrackEntryMapper.Cols`, after the columns the
  older migration steps read (`LegacyContentIdx`). It is never filled from a different source than the values it speaks
  for (`KeepsOwnChromaMarker`).
- **Housekeeping**: `lastModified`, `analysisDuration`.
- **Identity** (nullable):
  - `fileMd5`: whole-file MD5, written only under `--file-md5`; otherwise never written, and `--migrate` strips it.
    MBXHub indexes `audioStreamSha256` only.
  - `fingerprint.v1`: written by `WriteFingerprintV1`, which defines its fields, the omit rules and the nested
    `mp3LameTag` object.
  - `audioStreamSha256`: computed alongside analysis (`ComputeAudioStreamSha256FromFile`) in every scan mode, and by
    `--hash-only --level stream`. FLAC hashes start at the first audio frame (`audioStreamSha256Source: "flac-frames"`,
    `GetFlacAudioRegion`), because TagLib#'s region includes the metadata blocks and a tag write changed the hash. They
    end before an ID3v1 or APE tag some programs add after the audio. The hash of a file with such a tag was once taken over
    the tag too: that value is computed in the same read, still counts as the same audio everywhere (`SameAudioHash`,
    `FindSameAudio`) and is never replaced in place, because a store keeps edge rows under it. A new analysis replaces it. The
    cache tiers and `--verify` also compute the TagLib-region hash in the same read and upgrade a matching older value in
    place (`audioStreamSha256-upgraded`). A FLAC retagged before upgrading matches neither; `--verify --backfill
    --accept-flac-tag-drift` re-keys it when the audio properties still match. `fingerprint.v1.audioHead64kMd5` uses
    the same anchor (`audioHead64kMd5Source`); `IsTagsOnlyChange` requires matching sources.
    AIFF hashes cover the sound chunk only (`GetAiffSoundRegionCore`; no source word, as for any hash of the region no
    tag edit moves). TagLib# names no region for an AIFF with no tags and names the tag chunk for one with tags, so
    earlier builds hashed the whole file or the tags. That earlier value is computed in the same read and upgraded in
    place when it matches the entry of the same path (cache tiers, `--verify --backfill`). It never finds another
    path's entry (`EarlierHashOfAudio`): two files with the same tags had the same earlier hash. In a store, edges kept
    under the earlier hash do not follow the upgrade; `--refresh` makes them again.
    Ogg Vorbis and Opus hashes cover what the pages carry, less the comment packet (`OggPacketHasher`, fed in the same
    read; no source word). TagLib#'s region holds the page headers, and a comment that grows onto another page
    renumbers every page after it, so the hash earlier builds took over that region changed with such an edit. That
    earlier value is computed in the same read and treated as the FLAC one with a tag at the end is: it counts as the
    same audio everywhere and is never replaced in place. A new analysis replaces it. Any other Ogg stream (Speex, FLAC
    in Ogg) is hashed over TagLib#'s region as before. `fingerprint.v1.audioHead64kMd5` still starts at that region.
- **Sony SMFM (12-TONE)** (nullable; off by default): read only under `--smfm`, config `smfm` or `--refresh-smfm`
  (`ResolveNoSmfm`); `--no-smfm` overrides, and a typed `--smfm` beats a config `no-smfm` (`DropConfigArgsOverriddenBy`).
  Read on a cache miss by `SmfmReader`; on a cache hit `RebuildCacheEntryCore` carries the block forward (an unchanged
  mtime means an unchanged tag). `--refresh-smfm` forces a read on hits.
  - Fields: `smfmScores` (raw slot scores, `int[10]`, 0-255), `smfmChannel` (argmax slot index; not a mood channel),
    `smfmChannelName` (always null; the slots are not Sony's mood channels), `smfmBpm` (Sony GBPM).
  - Old `sensme*` keys are read as a fallback and renamed by `--migrate`.
  - `--strip-smfm` removes the SMFM fields (never entries), both key generations (`SmfmJsonKeys`), and writes the
    `.mbxs` sidecar again; the hub starts from the sidecar, so a JSON-only edit changes nothing. `--refresh-smfm` cannot clear a block
    (`ApplySmfmInPlace` returns early when the file has none), which is why the strip verb exists.
  - Any arousal/valence reading of SMFM belongs downstream, never in truedat. Format docs: `smfm-tools/`.
  - `--list-missing-smfm [path]` (read-only) writes `mbxmoods-smfm-missing.csv`. It is not in `--stats`'s Recommended
    block: truedat never writes SMFM, and the advisor names only gaps a command can close.
- **The verdict** (the nested `truedat` object): `hiresGenuine` + `hiresConfidence`, `lossyTranscodeLikely` +
  `lossyTranscodeConfidence`, `method`.
  - The hi-res gate needs lossless, 24-bit or more, **and** `sampleRate > 44100`. Without the rate term, CD-rate files
    read `"yes"` on the two bit-depth measures alone (`lowestNonZeroBit`, `effectiveBits`); do not remove it. `prov: pad16` still applies below the gate (padding is a bit-depth
    fact at any rate): `pad16` when both bit-usage signals agree, `pad16?` from one.
  - Computed at write time by `ComputeTruedatVerdict` from stored features and never persisted, so a threshold change
    ships without a rescan.
  - Values are `"yes"` / `"no"` / `"unknown"` / `"n/a"`, never a bool: collapsing "unknown" into yes or no is the error
    the block exists to avoid.
  - Optional `prov` (`pad16` | `tc` | `up44` | `lossy`, joined with `+`) and `content` (`speech` | `silence` |
    `silence?`), each omitted when empty.
  - The block is omitted when no axis decided yes or no **and** neither `prov` nor `content` is set. The second half
    matters: a silence-only track decides no axis, so an axes-only rule would hide its own flag.
  - Method tag `truedat-v1-fft-rategate-2026-08-28`; it changes when thresholds are retuned. `--audit` prints each
    signal's vote and weight to stderr.
  - **`speechLikely`** (`speechLikely`, `speechConfidence`, `speechMethod`; tag
    `truedat-speech-v1.3-untuned-2026-08-13`): talk vs. music from stored features (danceability, chordsStrength,
    silenceRate60dB, zeroCrossingRate, bpmFirstPeakWeight, keyVotes.edma strength). Computed at write time, so it applies
    to the whole catalog on the next save. `"yes"` also needs the zero-crossing signal to fire (tone and ambient beds look
    like talk on the other signals) and `danceability < 0.50` (sparse, live or free-form instrumental music looks like
    speech on everything else; genuine speech sits near 0).
  - No verdict removes an entry. `--migrate` strips legacy fields only (`valence` / `arousal`, `audioMd5`,
    `chromaprint`, `chromaprintDuration`, `fileMd5` unless `--file-md5`) and renames `sensme*` to `smfm*`.
  - `RecomputeSpeechLikely` is the JSON-node twin of the verdict's speech block, for a caller with no `TrackEntry`. It
    has no production caller; the self-test `list-speech recompute matches the TrackEntry path` keeps it in step. Extend
    it whenever the speech inputs change.
  - `--list-speech [path]` (`RunListSpeech`) lists every `speechLikely == "yes"` entry. `--stats` reports two separate
    lines: `Speech (acoustic)` (equal in count to `mbxmoods-speech.csv`) and `Speech (genre label)` (`genre == "Podcast"`
    but not acoustic yes, pointing at a genre rule, `kind:genre, value:Podcast`). Review the CSV, add a rule, run `--apply-exclusions`; the verdict is
    untuned.

## The emission registry

`FieldPolicy` loads `mbxmoods-schema.json` from beside the exe; anything not listed is written. A field in its
`excluded` block is skipped by the writer and stripped by `--fixup`. Cut: `bpmHistogram` and `trackId`.
