#!/bin/sh
# data-gate - refuse commits and pushes that carry generated data or a local user-profile path.
#
# Truedat is a public repository. Scan output (mbxmoods-*.json, mbxmoods-*.csv) records absolute
# paths from the machine it ran on, and a committed review file once published an account name
# that way. .gitignore keeps new output out of `git add .`, but it cannot stop a forced add, a file
# that is already tracked, or an old local commit that only leaves the machine when it is pushed.
# This gate covers those, at commit time and again at push time.
#
# Usage:
#   data-gate.sh staged           check what is staged                          (pre-commit)
#   data-gate.sh commits <revs>   check every commit in <revs>, rev-list style  (pre-push)
#
# Exit 0 = clean, 1 = blocked, 2 = usage. Enable once per clone:
#   git config core.hooksPath .githooks

set -u

fail=0

report() {
  printf 'data-gate: %s\n' "$1" >&2
  fail=1
}

# Generated scan output. The schema is documentation, and the tracked mbxmoods.json fixture has no
# dash, so neither is output.
is_data_file() {
  case "$1" in
    mbxmoods-schema.json|*/mbxmoods-schema.json) return 1 ;;
    mbxmoods-*.json|*/mbxmoods-*.json|mbxmoods-*.csv|*/mbxmoods-*.csv) return 0 ;;
  esac
  return 1
}

# Vendored third-party source keeps its upstream contents.
is_exempt() {
  case "$1" in
    essentia-build/essentia-src/*) return 0 ;;
  esac
  return 1
}

# A drive-letter user-profile path, with one or more backslashes or slashes as separators so the
# escaped form inside JSON is caught too. Placeholder account names are how docs write example
# paths: they are removed from a line FIRST and only the remainder is tested, so a real path that
# shares a line with a placeholder is still caught. Never exclude whole lines by content.
sep='(\\|/)+'
profile="(^|[^A-Za-z])[A-Za-z]:${sep}Users${sep}"
placeholder="${profile}(you|<you>|builder|user|<user>|USERNAME|%USERNAME%|Public|Default)([^A-Za-z0-9_]|\$)"

# $1 = where (for messages), $2 = repo path, remaining args = a git command printing that path's patch.
check_path() {
  where=$1
  path=$2
  shift 2

  is_exempt "$path" && return 0

  if is_data_file "$path"; then
    report "$where: $path is generated scan output and records local paths; keep it out of the repo"
    return 0
  fi

  hits=$("$@" | sed -n 's/^+//p' | grep -v '^++' | sed -E "s#${placeholder}##g" | grep -E "$profile" | head -n 3)
  if [ -n "$hits" ]; then
    report "$where: $path adds a local user-profile path:"
    printf '%s\n' "$hits" | sed 's/^/    /' >&2
  fi
}

newline='
'

# git with file names as they are: by default it quotes and escapes one that is not plain ASCII, which then matches no file.
git_names() {
  git -c core.quotepath=false "$@"
}

# A list git could not give is a block, never an empty list.
need() {
  [ "$1" -eq 0 ] || report "git could not list what to check ($2)"
}

case "${1:-}" in
  staged)
    IFS=$newline
    paths=$(git_names diff --cached --name-only --diff-filter=ACMR); need $? "staged files"
    for path in $paths; do
      check_path "staged" "$path" git diff --cached -U0 --no-color -- "$path"
    done
    ;;
  commits)
    shift
    IFS=$newline
    commits=$(git rev-list "$@"); need $? "commits"
    for commit in $commits; do
      short=$(git rev-parse --short "$commit")
      # Every commit on its own: a data file added and later deleted inside the push still ships. -c lists what a merge
      # commit itself changed.
      paths=$(git_names diff-tree --root --no-commit-id --name-only -r -c --diff-filter=ACMR "$commit"); need $? "files of $short"
      for path in $paths; do
        check_path "commit $short" "$path" git show -U0 --no-color --format= "$commit" -- "$path"
      done
    done
    ;;
  patch)
    # Check a patch read from stdin as if it changed <path>. Lets the rules be tested without
    # making commits: data-gate.sh patch some/file.md < change.patch
    if [ -z "${2:-}" ]; then
      echo "usage: data-gate.sh patch <path> < patch" >&2
      exit 2
    fi
    check_path "patch" "$2" cat
    ;;
  *)
    echo "usage: data-gate.sh staged | commits <rev-list arguments> | patch <path>" >&2
    exit 2
    ;;
esac

if [ "$fail" -ne 0 ]; then
  echo "data-gate: blocked. Untrack data with 'git rm --cached <file>', or write the path with a placeholder such as <you>." >&2
  echo "data-gate: if you are certain it is not data, bypass this one time with --no-verify." >&2
  exit 1
fi
exit 0
