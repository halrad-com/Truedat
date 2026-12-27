# Building Essentia x64 for Windows

The Essentia `streaming_extractor_music.exe` shipped with Truedat was a **32-bit** binary from the official MTG project. No 64-bit Windows build has ever been published. The 32-bit binary hits the 2 GB address space limit on large audio files, causing `bad_alloc` failures.

This project cross-compiles a **64-bit** static binary using WSL2. The x64 build was completed Feb 13, 2026.

## Pre-Built x64 Binaries

Ready-to-use 64-bit binaries are in `essentia-build/output-x64.1/` (original
x64 port) and `essentia-build/output-x64.2/` (adds the ChordsDetection
large-file patch, ~13.5 h track ceiling) — 54 tools each, including the primary
`essentia_streaming_extractor_music.exe` (28MB). These are static binaries with
no external dependencies. See
[`essentia-build/OUTPUT-BUILDS.md`](OUTPUT-BUILDS.md) for the
differences between the two builds.

Later builds of the music extractor alone live in `essentia-build/output-x64.3/` onward,
one folder per build. **The current one is `essentia-build/output-x64.11/`**, built by
`essentia-build/run-x11-build.sh` with the profile-guided, link-time-optimized recipe of
`.8`. `OUTPUT-BUILDS.md` records what each build changed and how it was verified;
`essentia-build/BUILD.md` describes the build steps.

The deployed Truedat distribution is in [`dist/truedat/`](../dist/truedat/). It ships one extractor, the x64 `output-x64.11` build.

For a full list of all tools and what they do, see [`essentia-build/tools-summary.md`](tools-summary.md).

## Building from Source

For step-by-step environment setup from a fresh machine, see [`essentia-build/bringup.md`](bringup.md).

### Quick Start

**Option A — Use pre-built dependency archive** (skip the 30-60 min dep build):

```bash
cp -r /mnt/c/.../truedat/essentia-build ~/essentia-build
cd ~/essentia-build/3rdparty
tar xzf ../3rdparty-x64-deps.tar.gz
cd ..
bash build_essentia.sh
```

**Option A' — Build in place on `/mnt/c`** (no copy to Linux home; used for the
2026-07-10 rebuild). The archived `.pc` files hardcode `/home/builder/...`, so
rewrite their prefixes first:

```bash
cd /mnt/c/Users/<you>/source/repos/truedat/essentia-build
tar xzf 3rdparty-x64-deps.tar.gz -C 3rdparty/
sed -i "s|/home/builder/essentia-build/3rdparty|$(pwd)/3rdparty|g" 3rdparty/lib/pkgconfig/*.pc
bash build_essentia.sh          # full build, ~19 min at -j8
# or, to resume/limit memory: bash resume-build.sh  (waf -j8, no reconfigure)
```

Caveats that bit us (details in `essentia-build/BUILD.md` Rebuild Notes):
WAF's default `-j$(nproc)` can OOM-kill mingw when the WSL VM is short of memory (use `-j8`);
a killed build loses all incremental state (WAF saves it only on clean exit),
so let it run uninterrupted.

**Option B — Build everything from source:**

```bash
cp -r /mnt/c/.../truedat/essentia-build ~/essentia-build
cd ~/essentia-build
bash build_3rdparty.sh    # ~30-60 min
bash build_essentia.sh    # ~10-20 min
```

Output: `output-x64/essentia_streaming_extractor_music.exe` (64-bit, 28MB)

### Prerequisites

WSL2 with Ubuntu 24.04:

```bash
sudo apt-get update && sudo apt-get install -y \
    build-essential cmake pkg-config python3 nasm yasm curl \
    g++-mingw-w64-x86-64
```

## Background

- **Source**: Essentia v2.1-beta6-dev (MTG/essentia on GitHub, AGPL-3.0)
- **Build system**: WAF (Python-based), cross-compiles from Linux using MinGW-w64
- **Official approach**: Cross-compile for i686 (32-bit) from Linux. No native MSVC path.
- **Our approach**: Same pipeline, retargeted to x86_64

All build scripts live in `essentia-build/`. The Essentia source tree is in `essentia-build/essentia-src/`.

## Third-Party Dependencies

All built as static libraries and linked into a single .exe.

| Library | Version | Purpose |
|---------|---------|---------|
| Eigen3 | 3.3.7 | Linear algebra (header-only) |
| FFTW | 3.3.2 | FFT computation |
| FFmpeg | 7.1.1 | Audio file decoding |
| LAME | 3.100 | MP3 encoding |
| libsamplerate | 0.1.8 | Audio resampling |
| zlib | 1.2.12 | Compression (TagLib dependency) |
| TagLib | 1.11.1 | Audio metadata reading |
| libyaml | 0.1.5 | YAML output |
| Chromaprint | 1.5.1 | Audio fingerprinting |

## What Changed for x64

The official Essentia build scripts target i686 (32-bit). The following changes were made:

| Change | i686 (original) | x64 (ours) |
|--------|-----------------|------------|
| Cross-compiler | `i686-w64-mingw32` | `x86_64-w64-mingw32` |
| FFmpeg arch | `--arch=x86_32` | `--arch=x86_64` |
| FFmpeg memalign | `--enable-memalign-hack` | removed (x64 doesn't need it) |
| FFTW stack boundary | `--with-incoming-stack-boundary=2` | removed (x64 ABI guarantees 16-byte alignment) |
| FFTW extensions | SSE2 only | SSE2 + AVX |
| WAF compiler refs | hardcoded i686 | pre-configure sed patch to x86_64 |

## Directory Layout

```
truedat/
├── essentia-build/
│   ├── build-readme.md         # This file
│   ├── build_config.sh         # x64 config: HOST, library versions, compiler flags
│   ├── build_3rdparty.sh       # Master script: builds all deps in order
│   ├── build_essentia.sh       # Builds Essentia + patches WAF for x64
│   ├── run-x11-build.sh        # Builds the current extractor (output-x64.11)
│   ├── bringup.md              # Full environment setup guide
│   ├── tools-summary.md        # Summary of all 54 built tools
│   ├── 3rdparty-x64-deps.tar.gz  # Pre-built deps archive (skip dep build)
│   ├── 3rdparty/
│   │   ├── build_eigen3.sh ... build_chromaprint.sh  # Individual dep scripts
│   │   ├── include/            # (created by build)
│   │   └── lib/                # (created by build)
│   ├── essentia-src/           # Full Essentia source tree
│   ├── output-x64/             # build_essentia.sh output (not in the repository)
│   └── output-x64.N/           # One folder per released build; .1 and .2 hold all 54 tools
├── dist/
│   └── truedat/                # Deployed Truedat + the x64 extractor
└── Truedat/                    # Truedat C# source
```

## Deploy

From the repository root, copy the versioned extractor built with `run-x11-build.sh`. The current build is `output-x64.11`. The unversioned 54-tool build serves as a toolchain check.

```cmd
copy essentia-build\output-x64.11\essentia_streaming_extractor_music.exe dist\truedat\essentia_streaming_extractor_music.exe
```

Check the unsigned binary against [DEPS.md](../DEPS.md) before signing a distribution copy. If a rebuild has a new hash, verify its outputs and update Truedat's build recognition before distributing it. Signing an already recognized build preserves its identity in Truedat.

Pair the extractor with the matching scanner and run `truedat --version`. For the current pair, expect `output-x64.11 (current)`. See the [build comparisons](OUTPUT-BUILDS.md) for the timing method and output checks.

## Troubleshooting

See [`essentia-build/bringup.md`](bringup.md) for a comprehensive list of issues encountered and fixes applied during the first build.
