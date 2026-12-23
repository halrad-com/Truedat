# SMFM — Sony 12 TONE ANALYSIS Wire Format (unofficial)

> **Unofficial, reverse-engineered documentation. Not a Sony specification.**
> Canonical state of knowledge (known / open / falsified): **`SMFM-KNOWLEDGE.md`** — when this
> file and that one disagree, that one wins.

Notes on the binary payload Sony uses to store 12 TONE / SensMe analysis results across
SonicStage, x-APPLICATION, Media Go, VAIO MusicBox and Music Center for PC.

**Status: working draft.** Container layout is confirmed. Sub-block payload semantics range from
confirmed (`GBPM`) to hypothesis — each row in the table below carries its confidence tier.

## Provenance

- The same payload bytes travel in four carriers (all confirmed by observation):
  1. **FLAC** — `APPLICATION` block with 4-char ID `SMFM` (`0x534D464D`). Sony has **not**
     registered this ID with IANA (only `SONY` / `0x534F4E59` for Sony Creative Software is
     registered against RFC 9639).
  2. **MP3** — ID3v2 `GEOB` frame, mime `application/SMFMF`, description `USR_SMFMF`.
  3. **WMA** — ASF Extended Content Description, attribute name `SMFMF`.
  4. **Sidecar** — for containers where embedding is awkward (e.g. WAV), file
     `%APPDATA%\Sony\Music Center\fringe\audio\<2-char prefix>\<id+base64>\smfmf.bin`,
     referenced by the `smfmf` field in the track's `tracks.db` JSON record.
- Written by `MMLib11.dll` (**M**eta**M**usic **Lib**rary v11) shipped in
  `C:\Program Files (x86)\Sony\Music Center\AVLib\`.
- The constant 8-byte magic inside every sub-block is `STAEMMLW` for PC-written payloads and
  `STAESMML` for Walkman-written ones (same TLV layout either way). `STAEMMLW` is almost
  certainly "**S**ound **T**one **A**nalysis **E**ngine — **M**usic **M**arkup **L**anguage
  **W**riter". The `SMFM` expansion itself is inference (working hypothesis: **S**ound **M**usic
  **F**eature **M**etadata) — treat it as a working label until something authoritative surfaces.

## Container layout

The SMFM payload is a flat sequence of TLV sub-blocks with a fixed 20-byte header each.

```
Per sub-block header (20 bytes):
  +0  4 bytes  : sub-tag FOURCC                  (GBPM, STBF, STSA, STMO, STHF, STMM, ...)
  +4  8 bytes  : "STAEMMLW" / "STAESMML"         (ASCII magic)
  +12 4 bytes  : flags / version                 (always 01 00 80 00 in observed data)
  +16 4 bytes  : payload length N                (big-endian uint32)
  +20 N bytes  : payload
```

Sub-blocks are written back-to-back; no padding between them. The six common sub-blocks below
sum exactly to the FLAC APPLICATION payload size and the `smfmf.bin` file size, in every sample
observed.

## Sub-blocks (observed on analyzed tracks)

| Tag    | Typical Len | Confidence | Meaning |
| ------ | ----------- | ---------- | ------- |
| `GBPM` | 4           | confirmed  | **G**lobal **BPM** — float32 big-endian |
| `STMO` | 160         | confirmed (structure) | 10 whole-track mood-model scores, replicated 4× (sub-indices NOT temporal — see below). Slots do **not** map 1:1 to SensMe channels. |
| `STBF` | 36          | partial    | NOT a 12-tone chroma (hypothesis falsified 2026-06-27). Fixed-axis spectral feature vector: 2 header scalars + 33-value body + `0xff` sentinel at offset 28. Largely redundant with open-source spectral descriptors (R² up to 0.77). |
| `STHF` | 160         | partial    | 40 high-level feature scores, one per fixed feature id. Structure decoded; what each feature is, is not known. NOT a curve over time. |
| `STSA` | 4 × values  | confirmed  | Chorus start times in milliseconds, big-endian uint32: the main chorus first, then every chorus in order, the main one included. They are the starts of the Chorus sections in `STMM`. |
| `STMM` | 62 + 58 × zones + 10 × events | confirmed | The song's timeline: its keys, sections (Intro, Verse, Chorus, Interlude, Ending), chords and beats, each at a bar, a beat and a sample. See "STMM" below. |
| `STNM` | ?           | undecoded  | Present in Msc.dll's tag list; never captured/decoded |
| `GVNM` | ?           | undecoded  | Present in Msc.dll's tag list; never captured/decoded |

### GBPM — confirmed

```
47 42 50 4d                   "GBPM"
53 54 41 45 4d 4d 4c 57       "STAEMMLW"
01 00 80 00                   flags
00 00 00 04                   length = 4 (BE)
42 ae 12 b0                   payload = float32 BE = 87.034 (BPM)
```

A slow swing track: 87.034 BPM — plausible.

### STMO — mood-model scores

160 bytes = 40 × 4-byte entries of `01 SL SI VV`:

- `01` — constant tag/type byte
- `SL` — slot index 0–9 (10 distinct values observed)
- `SI` — sub-index 0–3. **NOT temporal.** Raw-byte-verified: the 4 sub-indices
  are IDENTICAL on every track checked. The earlier "per-segment / per-quarter" reading is
  **falsified** — STMO is a single whole-track value replicated 4×; averaging the replicas is a
  no-op. There is no within-track mood arc in STMO, or anywhere in the payload.
- `VV` — score byte 0–255. `0xFE` (254) appears as a degenerate/junk value on some tracks
  (observed on low-quality live recordings) — "analyzed" does not imply "usable".

Example (the same track), decoded slot scores: `[49, 37, 45, 47, 24, 40, 0, 55, 24, 61]`.

The 10 slots are **per-slot scores over Sony's internal mood model** — they do **not** map 1:1
to the SensMe channel names shown on devices. A live device test established that SensMe
channels are overlapping *regions on a 2-D arousal × valence canvas*, not bins of these slots;
the slot argmax does not predict the device channel. Details and the falsified earlier
slot→channel tables: `SMFM-KNOWLEDGE.md`.

### STHF — 40 high-level feature scores

160 bytes = 40 × 4-byte entries of `08 II VV 00`:

- `08 II` — feature id, `0800` to `0827`
- `VV` — score
- `00` — pad

Each record is a different feature of the whole track. Sony's reader calls the block
`HighLevelFeaturesFrame` and prints each record as an id, a score and a pad. A score and the one
after it are unrelated, where neighboring points of a curve would be close. The earlier reading of
this block as an energy curve across the track is **falsified**. What each feature is, is not known.

### STSA — chorus start times

Big-endian uint32 values, in milliseconds. The first is the main chorus. The rest are every chorus
in ascending order, and the main one is among them. Sony's reader calls the block
`ChorusPhraseFrame`.

The times are the starts of the Chorus sections in `STMM`, to the millisecond. Two exceptions:

- A song with no Chorus section holds the time of its first beat, twice.
- In some songs the list is the first beat and then the Chorus starts, and the first beat is given
  as the main one.

### STMM — the song's timeline: keys, sections, chords and beats

The largest block, and the only one that follows the song through time. All numbers are
big-endian. It has two parts: a table of zones, then a list of events. Its size is
6 + 58 × zones + 56 + 10 × events, so it grows with the number of beats and chords.

**Part 1, the zones**

- +0 uint32: bytes of the table after this field, 2 + 58 × zones
- +4 uint16: number of zones
- +6 the zones, 58 bytes each:

| Offset | Size | What |
| --- | --- | --- |
| 0 | 2 | zone number, from 0 |
| 2 | 4 | byte offset, in the event list, of the zone's first event |
| 6 | 4 | byte offset of the next zone's first event; for the last zone, of the last event |
| 10 | 16 | `ff` |
| 26 | 4 | tempo, float32, the same value as `GBPM` |
| 30 | 2 | meter, `04 04` |
| 32 | 2 | bars: from the bar the zone starts in to the bar the next one starts in, both counted. The first zone counts from bar 0 |
| 34 | 1 | 0 |
| 35 | 1 | `0x80` + key, 1 = C, 2 = C#, … 12 = B |
| 36 | 22 | 0 |

A zone is a stretch of the song in one key. Every zone of a song has the same tempo and meter, so
a new zone always means a new key.

**Part 2, the events.** Offsets from the end of part 1:

- +0 uint32: bytes after this field
- +4 uint32: header length, 44
- +8 uint32: sample rate of the file
- +12 uint32: samples in the song
- +16 uint32: first sample, 0
- +20 uint32: last sample
- +24 `02 10 00 04`, then `ff ff ff ff`
- +32 uint32: number of events
- +36 four pairs of uint16 type and uint16 count: `0100` beats, `0900` chords, `1000` sections, `2f00` marks
- +52 uint32: bytes of events, 10 × the number of events
- +56 the events, 10 bytes each, in the order they happen:

| Offset | Size | What |
| --- | --- | --- |
| 0 | 2 | bar × 16 + beat. Bars count from 1, beats from 1 to 4 |
| 2 | 1 | type |
| 3 | 1 | flags |
| 4 | 2 | value |
| 6 | 4 | sample position, at the file's sample rate |

| Type | Event | Flags | Value |
| --- | --- | --- | --- |
| `01` | beat | `20` on the first beat of a bar, else `00` | `00ff` |
| `09` | chord, which holds until the next chord | `00` | `0x0400` + quality × 64 + degree × 4 + accidental |
| `10` | a section starts | `80` on the first beat of a bar, else `00` | section × 128 |
| `2f` | mark | `80` on the first beat of a bar, else `00` | number × 128 + kind |

**Chord.** Quality 1 = minor, 2 = major. Degree 1 to 7 is the step of the major scale of the key in
force. Accidental 0 = none, 1 = flat, 2 = sharp. So `0484` is I, `0450` is iv and `049d` is bVII.
With the key this gives the chord's name: in G, `0484` `048c` `0490` `0450` is G, B, C, Cm. The
root is (key − 1 + the scale step of the degree ± the accidental) mod 12. There are 24 chords:
12 roots, each major or minor. No sevenths or other kinds. The key is always a major key, so a
song in a minor key reads as its relative major, with its home chord on vi.

**Section.** 1 = Intro, 2 to 7 = Verse A to Verse F, 8 = Chorus, 10 = Interlude, 31 = Ending.
Intro is always the first section, and Ending, where there is one, the last.

**Mark kinds.** 1 = zone number (and −1 as the very last event); 2 = key, 1 to 12; 3 = tempo in
whole beats per minute, rounded down; 4 = always 0; `0x10` = start; `0x11` = end. A song starts,
at its first beat, with kinds 1, `0x10`, 2, 3, 4. Each later zone starts with kinds 1 and 2. A
song ends with kind `0x11` and then kind 1 holding −1.

**How sure this is.** The layout, the beats, bars and samples, the chord fields, the key and its
numbering, that zones are keys, and Chorus are confirmed: two readers written apart from each
other give the same keys, sections, chords and times for every block of a library-scale set, and
the Chorus starts are `STSA`'s times. The names Verse A to F and Interlude are likely, not proven:
Sony's analyzer prints sections with the words `Introduce`, `Verse` and a letter, `Chorus`,
`Interlude` and `Ending`, which is five kinds for the five kinds of value. Not known: what mark
kind 4 is for, and why a beat's value is `00ff`.

How good Sony's analysis is, is a separate question and is not measured here. A key change can be
false, and a minor chord can be heard as a major one.

**The newer kind.** A few files, the ones that also hold `VNDM`, `STNM` and `GVNM`, have a part 2
with header length 48, `02 10 00 05` and five pairs: `2f00`, `1000`, `0100`, `0800`, `3000`. The
events are still 10 bytes, and more bytes follow them. Zones can differ in tempo and meter, and
sample positions are signed. Chords are type `08`, in another encoding, and type `30` is likely
instruments. Types `08` and `30` are not decoded. A reader tells the kinds apart by the header
length and the four bytes at +24.

**Where to see it.** truedat keeps the block as bytes and does not decode it: with a store and
SMFM on, every block of a file is in the store's `smfm` view (`STORE.md`). MBXGO, which ships with
MBXHub, reads the timeline out of that view. For examples, open MBXHub's Labs page
(`/pages/labs.html`): it shows the timeline of the playing track, and of any track you look up, as
a row for each key and each section with its time, its bar and its chords. `mbxgo track <file>`
prints the same at a prompt, and `mbxgo track <file> --json` gives it as `inputs.smfm.timeline`.

## How Music Center for PC uses it

- **`tracks.db`** (`%APPDATA%\Sony\Music Center\db\tracks.db`) is a JSONL append log. Each track
  gets a record with file metadata, IDs, and an optional `analysis` block.
- Analysis flags: `{"twelveTone": 1}` means SMFM data is reachable for the track.
  `gracenote: 1/-1` is a separate flag for online text-metadata lookup (Gracenote supplies no
  audio analysis — see `SMFM-KNOWLEDGE.md`).
- For files that already contained SMFM (legacy rips), Music Center reads it in place and just
  sets the flag. No file modification.
- For newly-analyzed files, Music Center writes `fringe/audio/<prefix>/<id>/smfmf.bin` and adds
  `"smfmf": "<path>"` to the record. **Source files are not modified** during library import —
  a folder watcher observed zero source-file writes across import and analysis runs.

## Tools in this directory

- `flac_smfm_dump.py <file.flac>` — walk FLAC metadata blocks, hex-dump the SMFM payload, list
  candidate sub-tag tokens.
- `flac_smfm_diff.py <a.flac> <b.flac>` — diff two SMFM payloads sub-block by sub-block.
- `smfm_export.py` — decode a whole library (tracks.db mode or folder-scan mode) to portable JSON.
- `smfm_index.py` — walk `tracks.db`, produce a diagnostic CSV with decoded fields per track.
- `check_moods_smfm.py` — SMFM coverage report against a truedat `mbxmoods.json`.

## Open questions

1. **STBF body semantics** — 36 bytes = 2 header scalars (offset 0: 0–22 bell; offset 1: 50–207)
   + 33-value fixed-axis body + constant `0xff` at offset 28. Body argmax pins to fixed offsets
   21/23 regardless of musical key (not transposable) ⇒ fixed-axis features, not pitch classes.
   Remaining work: regress the body values against open-source descriptors to assign each offset
   a meaning (only the highest-R² offsets are characterized so far).
2. **STMM, the newer kind** — chord type `08` and type `30`, and the bytes after the events. In
   the usual kind: mark kind 4, and the beat value `00ff`.
3. **Flags `01 00 80 00`** — likely a version/type bitfield. Check whether older Media Go /
   x-APPLICATION rips carry a different value.
4. **STNM / GVNM** — capture and decode.
