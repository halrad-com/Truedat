#!/usr/bin/env bash
# Builds a candidate output-x64.9 extractor: output-x64.8's profile-guided + LTO
# recipe, UNCHANGED, over the x9 sources.
#
#   run-x9-build.sh <dest dir> <training list | profile.tar.gz> [<log file>]
#
# It does two things of its own and then hands over to run-x8-build.sh:
#
#   1. Checks the source's build id really says output-x64.9, so a candidate
#      cannot be built from a tree whose id was never rolled.
#
#   2. Records in the log which committed weights the build will compile in
#      (tempocnn/<model>.bin and its md5). It does NOT generate them: since
#      2026-12-08 the build itself does (essentia-src/src/wscript,
#      buildTempoCNNWeights), so every way of building gets them, not only this
#      one - a clean checkout built through build_essentia.sh or plain waf used
#      to reach the #include with nothing there. deeptemp is the model .9 ships;
#      a measurement build that wants deepsquare too passes
#      X8_CXXFLAGS_EXTRA=-DTEMPOCNN_WITH_DEEPSQUARE and must be configured from
#      scratch (the flag is a configure-time one).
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
# The log: none = spike-x9/build-x9.log under ROOT, relative = under ROOT,
# absolute = as given. run-x8-build.sh applies the same rule to the path handed
# to it, and is told to APPEND, so the lines written here survive. (Until
# 2026-12-08 x8 prefixed ROOT onto this absolute default and truncated the log
# on entry. Found in review.) The folder is created: a fresh checkout has no
# spike-x9/.
case "${3:-}" in
  "") LOG="$ROOT/spike-x9/build-x9.log" ;;
  /*) LOG="$3" ;;
  *)  LOG="$ROOT/$3" ;;
esac
mkdir -p "$(dirname "$LOG")" || { echo "run-x9-build.sh: cannot create the log's folder $(dirname "$LOG")"; exit 4; }
fail() { echo "$*" | tee -a "$LOG"; echo "EXIT=4" >> "$LOG"; exit 4; }
: > "$LOG"
echo "START $(date) run-x9-build.sh $*" >> "$LOG"

[ -n "${1:-}" ] && [ -n "${2:-}" ] || fail "usage: run-x9-build.sh <dest dir> <training list | profile.tar.gz> [<log file>]"

VER="$ROOT/essentia-src/src/essentia/utils/extractor_music/extractor_version.h"
grep -q '"output-x64\.9"' "$VER" || fail "$VER does not say output-x64.9 - roll the build id first"

bin="$ROOT/tempocnn/deeptemp.bin"
[ -f "$bin" ] || fail "no committed weights at $bin"
echo "weights: deeptemp from tempocnn/deeptemp.bin, md5 $(md5sum "$bin" | cut -d' ' -f1) (the build generates the .inc from it)" >> "$LOG"

echo "handing over to run-x8-build.sh (.8's recipe, unchanged), appending to this log" >> "$LOG"
X8_LOG_APPEND=1 exec bash "$ROOT/run-x8-build.sh" "$1" "$2" "$LOG"
