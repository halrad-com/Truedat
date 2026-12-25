# Truedat - External Dependencies

Binary dependencies not built by this project. Place alongside `truedat.exe` in `dist/truedat/`. truedat looks for each one beside `truedat.exe` first, then in the folders of PATH, and nowhere else.

`fpcalc.exe` is in `dist/truedat/` and on the deps branch. The FFmpeg binaries are `.gitignore`d — stored on the [`truedat-deps`](https://github.com/halrad-com/Truedat/tree/truedat-deps) branch via Git LFS.

## FFmpeg (Optional)

Enables the hi-res resample to 44.1 kHz before analysis (with its libsoxr), multi-channel audio downmixing, the `Unsupported codec` decode retry (e.g. `.opus`), the `bitUsage` / HF-analysis authenticity signals, and the standalone `--transcode` utility (`ffprobe.exe` matches source rate/depth).

| File | Size | SHA-256 |
|------|------|---------|
| `ffmpeg.exe` | 220 MB | `3ab4a9c404504ebff6662d6a48661db952f88ee7fb7d5949a711cad7a763b2cf` |
| `ffprobe.exe` | 220 MB | `ff181a5b52664aae7a9f673c3a718440706b33511e8a3e38064ff4f21f1a7bed` |
| `ffplay.exe` | 222 MB | `35fa7c57b0c9e7fe64991f70dff52c5a273fce47d0fc329e7820362108590700` |

- **Version**: `9.1-full_build-www.gyan.dev` (stable release)
- **Compiler**: gcc 16.2.0 (Rev6, MSYS2)
- **License**: GPL-3.0+ (`--enable-gpl --enable-version3`)
- **Download**: https://www.gyan.dev/ffmpeg/builds/ — "release full" build (`ffmpeg-9.1-full_build.7z`); the full build, not essentials: hi-res files are converted with its libsoxr
- **Branch**: [`truedat-deps`](https://github.com/halrad-com/Truedat/tree/truedat-deps)
- **Note**: Only `ffmpeg.exe` and `ffprobe.exe` are used by truedat. `ffplay.exe` ships with the FFmpeg distribution but is not needed.

## Chromaprint fpcalc (Optional)

With `--chromaprint` (config key `chromaprint`, off by default), `fpcalc.exe` beside `truedat.exe` or on PATH, and a store in force, truedat keeps each analyzed file's Chromaprint fingerprint in the store. The unmodified Windows x86-64 binary from the Chromaprint release.

| File | Size | SHA-256 |
|------|------|---------|
| `fpcalc.exe` | 4 MB | `1fff0e00387ae96eb461f9913511e3adfd4f634cf80c67c761fc88f69027251e` |

- **Version**: 1.6.2 (`chromaprint-fpcalc-1.6.2-windows-x86_64.zip`)
- **License**: LGPL-2.1 (Chromaprint's own source is MIT; the binary includes FFmpeg code)
- **Download**: https://acoustid.org/chromaprint
- **Branch**: [`truedat-deps`](https://github.com/halrad-com/Truedat/tree/truedat-deps)

## Essentia

The x64 extractor is built from `essentia-build/` (see `bringup.md`). The current build, `output-x64.10`, is in [`dist/truedat/`](https://github.com/halrad-com/Truedat/tree/main/dist/truedat). The [`truedat-deps`](https://github.com/halrad-com/Truedat/tree/truedat-deps) branch carries an older one, `output-x64.5`.

| File | Build | SHA-256 before signing |
|------|-------|---------|
| `essentia_streaming_extractor_music.exe` (`dist/truedat/`) | `output-x64.10` | `35b833c8958e4cfe6dcc1c71ed42ed5dcbdfe90e5b04826ff69a4cbdaa71b10d` |
| `essentia_streaming_extractor_music.exe` (`truedat-deps`) | `output-x64.5` | `5114426816ef64f11cb3b8c53844dc324cf420272ba9d757e148bc7edf224a98` |

The copy in `dist/truedat/` is signed by Halrad LLC, so its own hash differs. `SBOM.md` says how to check it.

### i686 (superseded)

The original 32-bit build was removed from the `truedat-deps` branch tip; the official Essentia builds are 32-bit only and hit a 2 GB memory ceiling on large audio files. It remains recoverable from that branch's history at commit `e0aef1c`.

| File | SHA-256 |
|------|---------|
| `essentia_streaming_extractor_music_i686.exe` | `c7847bd4c6e1c3a737b8cd5f94e7889792b086e368a6d71e2890229733b8bda1` |

- **Build date**: Feb 13, 2026
