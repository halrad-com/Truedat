#!/bin/sh
# data-gate - refuse commits and pushes that carry generated data or a local user-profile path.
#
# Truedat is a public repository. Scan output (mbxmoods-*.json, mbxmoods-*.csv) records absolute
# paths from the machine it ran on, account names included. .gitignore keeps new output out of
# `git add .`, but it cannot stop a forced add, a file that is already tracked, or an old local
# commit that only leaves the machine when it is pushed.
# This gate covers those, at commit time and again at push time. A commit message is public too, so it is
# checked for the same paths.
#
# Usage:
#   data-gate.sh staged           check what is staged                               (pre-commit)
#   data-gate.sh message <file>   check a commit message                             (commit-msg)
#   data-gate.sh commits <revs>   check every commit in <revs>, files and message    (pre-push)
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

# A user-profile path, in the three ways one machine writes it: with a drive letter and a colon, as Git Bash
# writes it (a slash, the drive letter, a slash), and as WSL writes it (the same under /mnt). Separators are
# one or more backslashes or slashes, so the escaped form inside JSON is caught too, and capitals do not
# matter (every test below ignores case). The two slash forms count only at the start of a path, so a folder
# of the repository with those names is not one. Placeholder account names are how docs write example
# paths: they are removed from a line FIRST and only the remainder is tested, so a real path that
# shares a line with a placeholder is still caught. Never exclude whole lines by content.
sep='(\\|/)+'
drive="(^|[^A-Za-z])[A-Za-z]:${sep}"
slashed="(^|[^A-Za-z0-9_./-])/(mnt/+)?[A-Za-z]/+"
profile="(${drive}|${slashed})Users${sep}"
placeholder="${profile}(you|<you>|builder|user|<user>|USERNAME|%USERNAME%|Public|Default)([^A-Za-z0-9_]|\$)"

# Lines read from stdin that hold a profile path, three at most.
profile_lines() {
  sed -E "s#${placeholder}##gI" | grep -iE "$profile" | head -n 3
}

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

  hits=$("$@" | sed -n 's/^+//p' | grep -v '^++' | profile_lines)
  if [ -n "$hits" ]; then
    report "$where: $path adds a local user-profile path:"
    printf '%s\n' "$hits" | sed 's/^/    /' >&2
  fi
}

# $1 = where (for messages), remaining args = a command printing a commit message.
check_message() {
  where=$1
  shift

  hits=$("$@" | profile_lines)
  if [ -n "$hits" ]; then
    report "$where: the commit message holds a local user-profile path:"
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
      check_message "commit $short" git log -1 --format=%B "$commit"
    done
    ;;
  message)
    if [ -z "${2:-}" ] || [ ! -f "$2" ]; then
      echo "usage: data-gate.sh message <file>" >&2
      exit 2
    fi
    # Lines that start with # are git's own notes in the editor. Git takes them out of the message.
    check_message "commit message" grep -v '^#' "$2"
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
    echo "usage: data-gate.sh staged | message <file> | commits <rev-list arguments> | patch <path>" >&2
    exit 2
    ;;
esac

if [ "$fail" -ne 0 ]; then
  echo "data-gate: blocked. Untrack data with 'git rm --cached <file>', or write the path with a placeholder such as <you>." >&2
  echo "data-gate: if you are certain it is not data, bypass this one time with --no-verify." >&2
  exit 1
fi
exit 0
