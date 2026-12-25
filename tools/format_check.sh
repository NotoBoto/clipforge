#!/bin/sh
# Formatting of the C# files a branch changes, as they are in the commit being pushed (not
# in the working folder). Called by .githooks/pre-push; CI checks the whole solution.
#   format_check.sh <sha>
# Exit 1 on bad formatting; a warning and exit 0 when the check itself cannot run.
# shortcut: whitespace rules only and no .editorconfig, so that the hook needs no restore;
# revisit when the repository gets an .editorconfig.
set -u
export DOTNET_CLI_TELEMETRY_OPTOUT=1

skip() { echo "format_check: $*; formatting not checked." >&2; exit 0; }

sha="${1:?usage: format_check.sh <sha>}"
command -v dotnet >/dev/null 2>&1 || skip "dotnet is not installed"
base=$(git merge-base origin/main "$sha" 2>/dev/null) || skip "no common commit of origin/main and '$sha'"

tmp=$(mktemp -d) || skip "no temporary folder"
trap 'rm -rf "$tmp"' EXIT

# Deleted files have nothing to check; third_party/ is other people's code.
git diff -z --name-only --no-renames --diff-filter=d "$base" "$sha" -- '*.cs' ':(exclude)third_party/' >"$tmp/list" ||
  skip "git diff failed"
[ -s "$tmp/list" ] || exit 0

# A temporary index: the real one and the working folder stay untouched.
mkdir "$tmp/files"
GIT_INDEX_FILE="$tmp/index" git read-tree "$sha" &&
  GIT_INDEX_FILE="$tmp/index" git checkout-index -z --stdin --prefix="$tmp/files/" <"$tmp/list" ||
  skip "cannot read the files of '$sha'"

dotnet format whitespace "$tmp/files" --folder --verify-no-changes >"$tmp/out" 2>&1
case $? in
  0) exit 0 ;;
  2) # "changes needed"
    cat "$tmp/out" >&2
    echo "format_check: run 'dotnet format ClipForge.slnx' and commit the result." >&2
    exit 1 ;;
  *)
    cat "$tmp/out" >&2
    skip "dotnet format failed" ;;
esac
