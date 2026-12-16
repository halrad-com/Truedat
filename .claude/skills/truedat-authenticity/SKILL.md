---
name: truedat-authenticity
description: Authenticity signals — fingerprint.v1, bitUsage, HF analysis, the verdict's known signal gaps and the --no-bitusage / --no-hf-analysis opt-outs. Read before touching the hi-res or transcode verdict.
---

## Authenticity signals

What a scan records about a file's authenticity:

- `bitDepth` and `encoder` in `fingerprint.v1`.
- `mp3LameTag`: the LAME header of an MP3.
- `bitUsage`: which bits of the samples are actually used.
- `hfEnergyRatio`: the share of energy at high frequencies.
- `hfSpectralStructure`: FFT-derived signals; Signal F adds weight 0.35 to the hi-res vote.
- The `truedat` verdict block, computed from all of the above. Current method tag: `truedat-v1-fft-rategate-2026-08-28`.

Known signal gaps (future work, not bugs):

- **No authenticity coverage for 16-bit 44.1 kHz lossless**, the commonest file in a ripped-CD library. `ComputeBitUsage`
  needs 24-bit or more, `ComputeHfAnalysis` needs more than 44.1 kHz, the transcode axis covers MP3/AAC only, and the
  hi-res axis abstains. A 16/44.1 FLAC is unanalyzed, not analyzed and passed. A 24/44.1 file still gets the bitUsage
  padding check (flac, alac, wav, aiff, wavpack); only the HF signals are missing. Closing it needs the spectral-ceiling and cliff
  detector in `BACKLOG.md`.
- An MP3 re-encoded by LAME twice reads "no": the second encode rewrites the Xing tag. It needs cascade-encode detection.
- `hfSpectralStructure.imagingSymmetry` is written but not used in the vote.

**Opt-outs for slow scans.** `--no-bitusage` skips `ComputeBitUsage` and omits the `bitUsage` block. `--no-hf-analysis`
skips `ComputeHfAnalysis` and omits `hfEnergyRatio`, `hfEnergyMethod` and `hfSpectralStructure`. Each saves one ffmpeg run
and a 30-second decode per track. The verdict is still written with fewer signals, so borderline cases more often read
`"unknown"`; `truedat.method` carries the algorithm tag either way. Both work with or without staging. The cache does not
treat entries scanned with these flags as partial: the fields are optional, as when ffmpeg is absent. Fill them later
with `truedat --verify --backfill --backfill-level features`.
