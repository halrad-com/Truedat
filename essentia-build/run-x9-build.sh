#!/usr/bin/env bash
# Builds a candidate output-x64.9 extractor: output-x64.8's profile-guided + LTO
# recipe, UNCHANGED, over the x9 sources.
#
#   run-x9-build.sh <dest dir> <training list | profile.tar.gz> [<log file>]
#
# It does exactly two things of its own and then hands over to run-x8-build.sh:
#
#   1. Generates the TempoCNN weights the build needs. They are derived from the
#      committed tempocnn/<model>.bin by tempocnn/gen_weights.py into
#      essentia-src/src/essentia/utils/tempocnn_models/<model>.inc, which
#      tempocnn_models.cpp includes - so the weights in the exe are provably the
#      committed bytes, and the 3.9 MB of generated C++ is not in the repository.
#      deeptemp only: that is the model .9 ships. A measurement build that wants
#      deepsquare as well passes X9_MODELS="deeptemp deepsquare" AND
#      X8_CXXFLAGS_EXTRA=-DTEMPOCNN_WITH_DEEPSQUARE, and must be configured from
#      scratch (the flag is a configure-time one).
#
#   2. Checks the source's build id really says output-x64.9, so a candidate
#      cannot be built from a tree whose id was never rolled.
#
# Delegating rather than copying is the point: "the recipe is .8's, unchanged" is
# a claim about the build, and it is true here by construction instead of by two
# scripts being kept in step. Everything .8's script documents still applies -
# the instrumented build, the training run through WSL interop, GCOV_PREFIX, the
# refusal to overwrite a committed exe, X8_OUT, X8_JOBS.
#
# The training profile .8's script writes leaves x9.tempocnn absent, and absent
# means on, so the training run DOES exercise the TempoCNN path and the new code
# is profiled like the rest. Do not add x9.tempocnn: 0 to it.
#
# Over ten minutes - launch through a one-shot scheduled task with a log.
set -u
ROOT="$(cd "$(dirname "$0")" && pwd)"
LOG="${3:-$ROOT/spike-x9/build-x9.log}"
fail() { echo "$*" | tee -a "$LOG"; echo "EXIT=4" >> "$LOG"; exit 4; }
: > "$LOG"
echo "START $(date) run-x9-build.sh $*" >> "$LOG"

[ -n "${1:-}" ] && [ -n "${2:-}" ] || fail "usage: run-x9-build.sh <dest dir> <training list | profile.tar.gz> [<log file>]"

VER="$ROOT/essentia-src/src/essentia/utils/extractor_music/extractor_version.h"
grep -q '"output-x64\.9"' "$VER" || fail "$VER does not say output-x64.9 - roll the build id first"

for m in ${X9_MODELS:-deeptemp}; do
  bin="$ROOT/tempocnn/$m.bin"
  inc="$ROOT/essentia-src/src/essentia/utils/tempocnn_models/$m.inc"
  [ -f "$bin" ] || fail "no committed weights at $bin"
  mkdir -p "$(dirname "$inc")"
  python3 -I "$ROOT/tempocnn/gen_weights.py" "$bin" "$m" "$inc" >> "$LOG" 2>&1 \
    || fail "could not generate $inc from $bin"
  echo "weights: $m from $(md5sum "$bin" | cut -d' ' -f1)" >> "$LOG"
done

echo "handing over to run-x8-build.sh (.8's recipe, unchanged)" >> "$LOG"
exec bash "$ROOT/run-x8-build.sh" "$1" "$2" "$LOG"
