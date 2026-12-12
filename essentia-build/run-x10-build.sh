#!/usr/bin/env bash
# Builds a candidate output-x64.10 extractor: output-x64.8's profile-guided + LTO
# recipe, unchanged (run-x8-build.sh), over the .10 sources, after checking that
# the source's build id says output-x64.10.
#
#   run-x10-build.sh <dest dir> <training list | profile.tar.gz> [<log file>]
#
# Over ten minutes - launch through a one-shot scheduled task with a log.
set -u
ROOT="$(cd "$(dirname "$0")" && pwd)"
VER="$ROOT/essentia-src/src/essentia/utils/extractor_music/extractor_version.h"
grep -q '"output-x64\.10"' "$VER" || { echo "$VER does not say output-x64.10 - roll the build id first"; exit 4; }
[ -f "$ROOT/tempocnn/deeptemp.bin" ] || { echo "no committed weights at tempocnn/deeptemp.bin"; exit 4; }
export X8_OUT="${X8_OUT:-x10}"
exec bash "$ROOT/run-x8-build.sh" "$@"
