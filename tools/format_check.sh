#!/bin/sh
# Formatting of the C# and worker/ Python files a branch changes, as they are in the commit
# being pushed (not in the working folder). Called by .githooks/pre-push; CI checks everything.
#   format_check.sh <sha>
# Exit 1 on bad formatting; a warning and exit 0 when the check itself cannot run.
# shortcut: C#: whitespace rules only and no .editorconfig, so that the hook needs no restore;
# revisit when the repository gets an .editorconfig.
set -u
export DOTNET_CLI_TELEMETRY_OPTOUT=1

warn() { echo "format_check: $*; formatting not checked." >&2; }
skip() { warn "$*"; exit 0; }

sha="${1:?usage: format_check.sh <sha>}"
base=$(git merge-base origin/main "$sha" 2>/dev/null) || skip "no common commit of origin/main and '$sha'"

tmp=$(mktemp -d) || skip "no temporary folder"
trap 'rm -rf "$tmp"' EXIT

# A temporary index: the real one and the working folder stay untouched.
export GIT_INDEX_FILE="$tmp/index"
git read-tree "$sha" || skip "cannot read '$sha'"

# files <folder> <pathspec>...: puts the changed files into $tmp/<folder>; fails when there are
# none. Deleted files have nothing to check.
files() {
  into="$tmp/$1"
  shift
  git diff -z --name-only --no-renames --diff-filter=d "$base" "$sha" -- "$@" >"$tmp/list" || { warn "git diff failed"; return 1; }
  [ -s "$tmp/list" ] || return 1
  mkdir "$into"
  git checkout-index -z --stdin --prefix="$into/" <"$tmp/list" || { warn "cannot read the files of '$sha'"; return 1; }
}

bad=0

# third_party/ is other people's code.
if files cs '*.cs' ':(exclude)third_party/'; then
  if command -v dotnet >/dev/null 2>&1; then
    dotnet format whitespace "$tmp/cs" --folder --verify-no-changes >"$tmp/out" 2>&1
    case $? in
      0) ;;
      2) # "changes needed"
        cat "$tmp/out" >&2
        echo "format_check: run 'dotnet format ClipForge.slnx --exclude third_party/' and commit the result." >&2
        bad=1 ;;
      *)
        cat "$tmp/out" >&2
        warn "dotnet format failed" ;;
    esac
  else
    warn "dotnet is not installed"
  fi
fi

# CI-2. pip may put ruff outside PATH, but then python finds it.
if files py 'worker/*.py'; then
  if command -v ruff >/dev/null 2>&1; then ruff=ruff
  elif python -m ruff --version >/dev/null 2>&1; then ruff="python -m ruff"
  else ruff=; fi
  if [ -n "$ruff" ]; then
    # The settings of the commit itself.
    git cat-file -e "$sha:worker/ruff.toml" 2>/dev/null && git show "$sha:worker/ruff.toml" >"$tmp/py/worker/ruff.toml"
    $ruff format --check --no-cache "$tmp/py" >"$tmp/out" 2>&1
    case $? in
      0) ;;
      1)
        cat "$tmp/out" >&2
        echo "format_check: run 'ruff format worker' and commit the result." >&2
        bad=1 ;;
      *)
        cat "$tmp/out" >&2
        warn "ruff format failed" ;;
    esac
  else
    warn "ruff is not installed"
  fi
fi
exit $bad
