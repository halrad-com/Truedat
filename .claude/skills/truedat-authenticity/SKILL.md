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

- **16-bit lossless audio at 44.1 kHz** gets neither high-resolution check. An abstention gives no evidence that the file passed. The bit-depth check needs FLAC, ALAC, WAV, AIFF or WavPack at 24 bits or more. The high-frequency check needs a rate above 44.1 kHz. A 24-bit FLAC at 44.1 kHz still gets the padding check. The transcode axis covers MP3 and AAC. See the proposed spectral ceiling and cliff detector in `BACKLOG.md`.
- An MP3 re-encoded by LAME twice reads "no": the second encode rewrites the Xing tag. It needs cascade-encode detection.
- `hfSpectralStructure.imagingSymmetry` is written but not used in the vote.

**Shared decode.** `ComputeCompanions` streams native-rate mono samples from FFmpeg for up to 30 seconds. A track longer than one minute uses a window starting a quarter of the way in. Shorter tracks start at zero. When both checks select the same window, one FFmpeg process feeds the bit tally and the FFT. Different windows run independently.

**Opt-outs.** `--no-bitusage` omits `bitUsage`. `--no-hf-analysis` omits `hfEnergyRatio`, `hfEnergyMethod` and `hfSpectralStructure`. Disabling one check still leaves a shared decode running if the other needs it. Disabling both avoids this decode. Other work, such as resampling for Essentia, can still use FFmpeg.

The verdict keeps its `truedat.method` tag and may read `"unknown"` with fewer signals. The flags work with or without staging. The cache accepts these optional omissions. Fill them later with `truedat --verify --backfill --backfill-level features`.
