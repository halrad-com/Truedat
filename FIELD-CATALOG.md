# mbxmoods.json field catalog

**Producer / consumer reference.** Truedat writes `mbxmoods.json` during a library scan; MBXHub's
AutoQ engine reads it. This lists every field truedat produces, its source, type, presence, and — at a
high level — what MBXHub uses it for.

- **Producers.** Most fields are **Essentia**-computed from the audio during a scan (grouped by wave
  below). The **Sony SMFM (12-TONE)** block is *read from embedded file tags* — truedat never computes
  it, it reads it when present. Identity/housekeeping fields come from TagLib and managed hashing.
- **Presence.** `always` = every analyzed track; `nullable` = omit-when-null (legacy entries,
  ffmpeg-absent installs, or content that doesn't produce it — the key is omitted, never written `null`).
- **Emission policy.** Which fields are written is governed by the field-policy registry
  `mbxmoods-schema.json` (`required` / `extended` / `excluded`; unlisted fields default to emitted). The
  raw BPM-vote histogram is **not** stored — only the peak summaries (`bpmFirstPeak*` / `bpmSecondPeak*`).
- **Consumer column.** A plain-language category of what MBXHub uses the field for. It is intentionally
  high-level; the exact scoring lives in MBXHub.

---

## Track metadata (always present)

| Field | Source | Type | MBXHub use |
|---|---|---|---|
| `artist` / `title` / `album` | iTunes XML (library scan) or TagLib (per-file modes) | str | display, dedup grouping |
| `genre` | same | str | genre exclusion rules, the `Speech (genre label)` count, hub-side filtering |

## Core features (always present)

| Field | Extractor source | Type | MBXHub use |
|---|---|---|---|
| `bpm` | `rhythm.bpm` | num | tempo matching |
| `key` | `tonal.key_edma.key` | str | harmonic (Camelot) matching |
| `mode` | `tonal.key_edma.scale` | str | harmonic (Camelot) matching |
| `spectralCentroid` | `lowlevel.spectral_centroid.mean` | num | acoustic-timbre feature |
| `spectralFlux` | `lowlevel.spectral_flux.mean` | num | acoustic-timbre feature |
| `loudness` | `lowlevel.loudness.mean` | num | level feature |
| `danceability` | `rhythm.danceability` | num | rhythm feature; speech-detection input |
| `onsetRate` | `rhythm.onset_rate` | num | rhythm feature |
| `zeroCrossingRate` | `lowlevel.zerocrossingrate.mean` | num | speech-detection input |
| `spectralRms` | `lowlevel.spectral_rms.mean` | num | level feature |
| `spectralFlatness` | `lowlevel.barkbands_flatness_db.mean` — Essentia's `spectral_flatness_db` (FlatnessDB over the Bark bands); equals `barkFlatness` | num | tonal-vs-noisy (flatness) feature. Was 0 on every track before 2026-08-11 (a key the extractor never writes) and the average of Bark/ERB/Mel from then to 2026-10-19; existing entries convert from the stored Bark value, no rescan |
| `dissonance` | `lowlevel.dissonance.mean` | num | tonal-tension feature |
| `pitchSalience` | `lowlevel.pitch_salience.mean` | num | tonal feature |
| `chordsChangesRate` | `tonal.chords_changes_rate` | num | chord-density feature |
| `mfcc[]` | `lowlevel.mfcc.mean` (13) | num[] | acoustic-timbre feature |

## Tonal / rhythm wave (2026-07-22, nullable)

| Field | Extractor source | Type | MBXHub use |
|---|---|---|---|
| `keyVotes.{krumhansl,temperley,edma}` | `tonal.key_*` `{key,scale,strength}` | obj | key confidence + agreement |
| `bpmFirstPeak` / `bpmFirstPeakWeight` / `bpmFirstPeakSpread` | `rhythm.bpm_histogram_first_peak_*` | num | tempo; speech-detection input |
| `bpmSecondPeak` / `bpmSecondPeakWeight` / `bpmSecondPeakSpread` | `rhythm.bpm_histogram_second_peak_*` | num | tempo half/double disambiguation |
| `chordsKey` / `chordsScale` | `tonal.chords_key` / `chords_scale` | str | chord feature |
| `chordsHistogram[24]` | `tonal.chords_histogram` | num[] | harmonic concentration/entropy (chord-tightness) |
| `chordsNumberRate` | `tonal.chords_number_rate` | num | chord feature |
| `tuningFrequency` (+3 temperament scalars) | `tonal.tuning_*` | num | tuning feature |
| `averageLoudness` | `lowlevel.average_loudness` | num | level feature; re-scan wave marker |

## Harmonic-texture + capture-once wave (2026-08-09, v0.5.4.7, nullable)

| Field | Extractor source | Type | MBXHub use |
|---|---|---|---|
| `hpcp12[12]` | `tonal.hpcp.mean` folded 36→12 (the three bins nearest each semitone), unit-max. Index 0 is A at the track's own estimated tuning; the cells ascend by semitone (A, A#, B … G#). Entries analyzed before 2026-11-13 grouped the bins one position off, which put a quarter of each note into the cell below; analyzing the track again corrects it | num[] | harmonic-texture matching (chroma) |
| `dynamicComplexity` | `lowlevel.dynamic_complexity` | num | dynamics feature; re-scan wave marker |
| `thpcp12[12]` | `tonal.thpcp` folded 36→12, unit-max | num[] | harmonic-texture (transposition-invariant chroma: rotated so the STRONGEST pitch class is at index 0 — often the tonic, not always; it is not key-transposed) |
| `chromaFold` | set by truedat, not read from the extractor | int | which rules produced this track's saved values. `2` = the corrected chroma grouping (each note's three bins in one cell); `3` = also beat energy and the energy fields kept at their full decimal places; `4` = also the codec named for `.asf` audio, AIFF and WavPack (`wma`, `aiff`, `wavpack`, formerly `other`) (the current number). Absent on a track written before the marker existed, so its rules are not recorded. Written for every analyzed track, with or without chroma. `--refresh-chroma` re-analyzes tracks whose marker is absent or older |
| `beatsIntervalMean/Stdev/Min/Max` | diffs of `rhythm.beats_position` (s) | num | beat-regularity feature |
| `spectralCentroidStdev` | `lowlevel.spectral_centroid.stdev` | num | within-track variability |
| `spectralEnergyStdev` | `lowlevel.spectral_energy.stdev` | num | within-track variability |
| `dissonanceStdev` | `lowlevel.dissonance.stdev` | num | within-track variability |
| `pitchSalienceStdev` | `lowlevel.pitch_salience.stdev` | num | within-track variability |
| `hpcpEntropyStdev` | `tonal.hpcp_entropy.stdev` | num | within-track variability |
| `zeroCrossingRateStdev` | `lowlevel.zerocrossingrate.stdev` | num | speech-detection feature (ZCR variability) |
| `mfccStdev[13]` | √diag(`lowlevel.mfcc.cov`) | num[] | speech/timbre feature (MFCC variability) |

## Extended features (nullable)

| Field | Extractor source | Type | MBXHub use |
|---|---|---|---|
| `dynamicRange` (+`dynamicRangeSource`) | LRA | num | mood (valence/arousal) model input |
| `loudnessMomentary` | loudness envelope | num | level feature; base re-scan canary |
| `loudnessShortTerm`, `replayGain` | loudness envelope | num | level features |
| `silenceRate20dB/30dB/60dB` | `lowlevel.silence_rate_*` | num | structure feature; `silenceRate30dB` is a speech-detection input |
| `spectralRolloff/Complexity/Entropy/Kurtosis/Skewness/Spread/StrongPeak/Energy` + 4 `spectralEnergyBand*` | `lowlevel.spectral_*` | num | spectral-timbre features |
| `spectralDecrease` | `lowlevel.spectral_decrease.mean` | num | spectral tilt (slope of amplitude vs frequency; negative ⇒ energy concentrated low). **Stored at 12 dp — the values sit at ~1e-9, and 6 dp rounds every track to `0.000000`** (the 2026-02-13 → 2026-08-11 bug). A stored exact `0` therefore means *annihilated by rounding*, not *measured zero* — the field is omit-when-missing, so a genuinely absent value is omitted rather than zeroed. Not repairable from the catalog: unlike `spectralFlatness` this is a direct extractor read, and the raw JSON is deleted at parse, so recovery needs a full re-analysis. No consumer today. |
| `spectralContrastCoeffs[]` / `spectralContrastValleys[]` | `lowlevel.spectral_contrast_*` | num[] | timbre features; `Coeffs` is a re-scan wave marker |
| `gfcc[]` | `lowlevel.gfcc.mean` | num[] | gammatone timbre feature (MFCC complement) |
| `hfc` | `lowlevel.hfc.mean` | num | timbre feature |
| Bark/ERB/Mel band stats (crest/flatness/kurtosis/skewness/spread × 3 = 15) | `lowlevel.{barkbands,erbbands,melbands}_*` | num | spectral-timbre features |
| `beatsLoudnessBandRatio[]` | `rhythm.beats_loudness_band_ratio.mean` | num[] | per-beat spectral balance feature |
| `beatsLoudness`, `chordsStrength`, `hpcpCrest`, `hpcpEntropy` | rhythm / tonal | num | timbre/tonal features; `chordsStrength`/`hpcpEntropy` are speech-detection inputs |

## Authenticity (nullable — fake-hi-res / transcode signals)

| Field | Source | MBXHub use |
|---|---|---|
| `bitUsage{lowestNonZeroBit,bottomBitActivity,effectiveBits,samplesAnalyzed,method}` | ffmpeg PCM walk | fake-hi-res verdict input |
| `hfEnergyRatio` (+`hfEnergyMethod`) | managed FFT | fake-hi-res verdict input |
| `hfSpectralStructure{flatness,peakToMean,imagingSymmetry}` | managed FFT | fake-hi-res verdict input |

## Verdict — nested `truedat` object (computed at write time, not persisted in the cache)

| Field | Meaning | MBXHub use |
|---|---|---|
| `hiresGenuine` / `hiresConfidence` | fake-hi-res verdict | authenticity signal |
| `lossyTranscodeLikely` / `lossyTranscodeConfidence` | transcode verdict | authenticity signal |
| `speechLikely` / `speechConfidence` / `speechMethod` | talk-vs-music classification | tracks classified `speechLikely == "yes"` are excluded from AutoQ picking |
| `prov` | compact provenance-defect codes, `+`-joined — `pad16` (16-bit content in a 24-bit container), `tc` (lossy re-encoded from lossy); `up44`/`lossy` reserved for the Tier 1 ceiling detector. Absent on a clean track | authenticity signal |
| `content` | non-music content class — `speech` (byte-cheap alias of `speechLikely == "yes"`) or `silence`; a `?` suffix marks low confidence. Absent on a clean track | content signal |
| `method` | algorithm/threshold tag | provenance |

## Sony SMFM (12-TONE) (nullable — read from file tags, not computed)

| Field | Meaning | MBXHub use |
|---|---|---|
| `smfmScores[10]` | raw STMO slot scores | downstream valence/arousal derivation |
| `smfmChannel` | dominant raw STMO slot (argmax) | downstream |
| `smfmChannelName` | always null (device-refuted) | not used |
| `smfmBpm` | Sony GBPM | tempo reference |

## Catalog header (once per file, not per track)

| Field | Meaning |
|---|---|
| `generatedBy` | the truedat build version that wrote the catalog |
| `generatedAt` | UTC ISO-8601 write timestamp |
| `trackCount` | entries in `tracks` (per part when the catalog is split) |
| `partIndex` / `totalTracks` | present only on multi-part catalogs (`mbxmoods.json.1`, `.2`, …), which readers merge transparently |

## Identity / housekeeping

| Field | Meaning | MBXHub use |
|---|---|---|
| `audioStreamSha256` (+`audioStreamSha256Source`) | content identity — the source key reads `flac-frames` when the hash is frame-anchored | cross-system content key / dedup |
| `fingerprint.v1{...}` | composite identity (codec/props/LAME tag) | dedup, verify; authenticity verdict input |
| `fileMd5` | whole-file MD5 (only written under `--file-md5`) | none (MBXHub indexes `audioStreamSha256`) |
| `lastModified`, `analysisDuration` | housekeeping | scan cache / ETA |

## Kept in the store only (not in `mbxmoods.json`)

A scan with a store keeps more about each file than the catalog carries. None of the following is a catalog field, and a
scan without a store keeps none of it. `STORE.md` describes the tables; `truedat --browse` shows them per file.

| What | Where in the store | Source |
|---|---|---|
| A file's lengths, each with its source (`container`, `library`, `decoded`) | view `duration` (`track_duration`) | file header, library XML, the analysis decode |
| What the file's tags declare, under one name per fact (`title`, `language`, `isrc`, `musicbrainz_albumid`, …) or the item's own name | `tag_fact`, names declared in `tag_fact_name` | TagLib |
| What was found in the file's comments and lyrics (links, ids, named stores, lyrics counts and hash, a `.lrc` beside the file, or what `--lyrics-files` names); never the text | `tag_found` | TagLib, the file beside it |
| The inventory of the file's tag items: block, id, declared encoding, size, picture type / dimensions / hash; no values | `tag_item` | TagLib |
| Which always-present fields hold a stand-in because the extractor gave none (`danceability` 0.5, `loudness` -20, …); `''` = all measured, NULL = unknown | `track_content.notMeasured` | the analysis |
| When the file's tags were last read and by which run, and the number of the last change to anything kept for it (`WHERE change_seq > N`) | `track_copy.tags_read_utc`, `tags_read_run_id`, `change_seq`; view `present_copy` | the scan, `--verify --backfill` |
| The Chromaprint fingerprint truedat computes | `value`, producer `fpcalc` | `fpcalc.exe` (optional) |
| The AcoustID fingerprint a tagger wrote into the file | `tag_fact`, name `acoustid_fingerprint` | TagLib |
| Edge rows (head and tail of each track) | `edge` | Essentia frames |

---

*Producer columns (field, source, type, presence) maintained by truedat. The MBXHub-use column is a
high-level summary; the authoritative emission list is `mbxmoods-schema.json`.*
