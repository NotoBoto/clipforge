#!/bin/sh
# Self-test of tools/format_check.sh (run by the "Windows build" job of ci.yml and by hand):
#   sh tools/test/format_check_test.sh
# Needs dotnet and ruff. Works in a temporary repository.
set -u
script="$(cd "$(dirname "$0")/.." && pwd)/format_check.sh"
fails=0
good='class A
{
    int x;
}'
bad='class A
{
  int   x;
}'

# check <expected exit code> <what>: checks the current commit.
check() {
  sh "$script" HEAD >/dev/null 2>&1
  got=$?
  if [ "$got" -ne "$1" ]; then
    echo "FAIL: want exit $1, got $got: $2" >&2
    fails=$((fails + 1))
  fi
}

commit() {
  git add -A && git -c user.name=t -c user.email=t@example.com -c core.hooksPath= commit -q -m t || exit 1
}

command -v dotnet >/dev/null 2>&1 || { echo "format_check_test: dotnet is not installed" >&2; exit 1; }
command -v ruff >/dev/null 2>&1 || python -m ruff --version >/dev/null 2>&1 || { echo "format_check_test: ruff is not installed" >&2; exit 1; }
tmp=$(mktemp -d) || exit 1
trap 'cd / && rm -rf "$tmp"' EXIT
cd "$tmp" && git init -q . || exit 1
git config core.autocrlf false

printf '%s\n' "$bad" >Old.cs
commit
git update-ref refs/remotes/origin/main HEAD
check 0 "nothing changed"

mkdir -p third_party
printf '%s\n' "$bad" >third_party/Their.cs
printf '%s\n' "$good" >"With space.cs"
commit
check 0 "good file; bad ones are old or third-party"

printf '%s\n' "$bad" >"With space.cs"
check 0 "bad file in the working folder only"
commit
check 1 "bad file in the commit"
printf '%s\n' "$good" >"With space.cs"
check 1 "bad file in the commit, fixed in the working folder only"

git rm -q -f "With space.cs"
commit
check 0 "bad file deleted"

printf '%s\n' "$bad" >Bad.cs
commit
check 1 "bad file again"
PATH="$(dirname "$(command -v git)"):/usr/bin:/bin" check 0 "no dotnet: a warning, not a failure"

# Python: worker/ only (CI-2).
git rm -q -f Bad.cs
mkdir -p worker stage01
printf 'x = 1\n' >worker/good.py
printf 'x  =  1\n' >stage01/old.py
commit
check 0 "good Python file; a bad one is outside worker/"
printf 'x  =  1\n' >worker/bad.py
check 0 "bad Python file in the working folder only"
commit
check 1 "bad Python file in the commit"
PATH="$(dirname "$(command -v git)"):/usr/bin:/bin" check 0 "no ruff: a warning, not a failure"
printf 'x = 1\n' >worker/bad.py
printf '%s\n' "$bad" >Bad.cs
commit
check 1 "good Python file does not hide a bad C# file"
git rm -q -f Bad.cs
long="x = [$(printf '1000000000, %.0s' 1 2 3 4 5 6 7 8)1]"
printf '%s\n' "$long" >worker/bad.py
commit
check 1 "a line longer than the default"
printf 'line-length = 120\n' >worker/ruff.toml
commit
check 0 "the settings of the commit are used"
git update-ref -d refs/remotes/origin/main
check 0 "no origin/main: a warning, not a failure"

if [ "$fails" -ne 0 ]; then
  echo "format_check_test: $fails failure(s)" >&2
  exit 1
fi
echo "format_check_test: ok"
