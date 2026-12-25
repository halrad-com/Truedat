# truedat-deps

Third-party binary dependencies for [Truedat](https://github.com/halrad-com/Truedat). Place these alongside `truedat.exe`.

This is the `truedat-deps` branch of the Truedat repo (binaries via Git LFS), kept out of `main`'s history and checked out locally as a sibling folder of the source checkout.

## Essentia

`essentia_streaming_extractor_music.exe` is the audio feature extractor Truedat invokes for a default scan. It is **built from source** (`essentia-build/` in the main repo) as a static x86-64 MinGW cross-compile — the official Essentia builds are 32-bit only and hit a 2 GB memory ceiling on large audio files. The former 32-bit `essentia_streaming_extractor_music_i686.exe` is no longer carried.

| File | SHA-256 | MD5 |
|------|---------|-----|
| `essentia_streaming_extractor_music.exe` (this file, signed) | `0c255486b7314dfda584dec066479c66b22e26431bb436344c880aef1f33b5b5` | `40465360f5cd5f246383eb3528053dc9` |
| the same build before signing | `35b833c8958e4cfe6dcc1c71ed42ed5dcbdfe90e5b04826ff69a4cbdaa71b10d` | `d74641d3e7ebe23821603c1e44e2959f` |

This is **`output-x64.10`**, the file shipped in Truedat's `dist/truedat/`, signed by Halrad LLC.

**Use it with Truedat 0.5.5.5-EV5.1 or later.** Earlier versions do not recognize the signed file: they refuse `--edges`,
and they save some chroma values without the correction this build needs. With an earlier version, update Truedat as well.

Truedat identifies the build by the MD5 it had before signing. `truedat --version` shows `output-x64.10 (current)`.
What each build changed is in `SBOM.md` in the main repo.

- **Version**: music extractor `music 2.0`, Essentia 2.1-beta6-dev
- **Architecture**: PE32+ x86-64 (static)
- **License**: AGPL-3.0 (commercial licensing available from UPF — https://essentia.upf.edu/licensing_information.html)
- **Upstream**: [Essentia](https://essentia.upf.edu/) by Music Technology Group, Universitat Pompeu Fabra
- **Build notes**: `essentia-build/bringup.md` in the main repo

## FFmpeg

Optional. Enables multi-channel downmixing, the `Unsupported codec` decode retry (e.g. `.opus`), the bitUsage / HF-analysis authenticity signals, and the standalone `--transcode` utility. Pre-built binary downloaded from the project below — not built by Truedat.

| File | SHA-256 |
|------|---------|
| `ffmpeg.exe` | `3ab4a9c404504ebff6662d6a48661db952f88ee7fb7d5949a711cad7a763b2cf` |
| `ffprobe.exe` | `ff181a5b52664aae7a9f673c3a718440706b33511e8a3e38064ff4f21f1a7bed` |
| `ffplay.exe` | `35fa7c57b0c9e7fe64991f70dff52c5a273fce47d0fc329e7820362108590700` |

- **Version**: `9.1-full_build-www.gyan.dev` (stable release)
- **Compiler**: gcc 16.2.0 (Rev6, MSYS2)
- **License**: GPL-3.0+ (`--enable-gpl --enable-version3`)
- **Download**: [GyanD release 9.1](https://github.com/GyanD/codexffmpeg/releases/tag/9.1) — "release full" build (`ffmpeg-9.1-full_build.7z`); the full build, not essentials: hi-res files are converted with its libsoxr
- **Note**: Truedat uses `ffmpeg.exe` (downmix / retry / authenticity / `--transcode`) and `ffprobe.exe` (`--transcode` source-property matching). `ffplay.exe` ships with the FFmpeg distribution and is unused.

## Chromaprint

Optional. With `fpcalc.exe` beside `truedat.exe` and a store in force, Truedat keeps each analyzed file's Chromaprint fingerprint in the store. Pre-built binary downloaded from the project below — not built by Truedat, and not modified.

| File | SHA-256 | MD5 |
|------|---------|-----|
| `fpcalc.exe` | `1fff0e00387ae96eb461f9913511e3adfd4f634cf80c67c761fc88f69027251e` | `f70b80a920ac3b024d668222b94db281` |

- **Version**: `fpcalc version 1.6.2 (FFmpeg Lavc62.11.100 Lavf62.3.100 SwR6.1.100)`
- **Architecture**: Windows x86-64
- **License**: LGPL-2.1 (Chromaprint's own source is MIT; the binary includes FFmpeg code)
- **Download**: [Chromaprint 1.6.2](https://github.com/acoustid/chromaprint/releases/tag/v1.6.2) — `chromaprint-fpcalc-1.6.2-windows-x86_64.zip`
- **Upstream**: [Chromaprint](https://acoustid.org/chromaprint) by Lukáš Lalinský
