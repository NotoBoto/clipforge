#!/bin/sh
# Self-test of tools/format_check.sh (run by the "Windows build" job of ci.yml and by hand):
#   sh tools/test/format_check_test.sh
# Needs dotnet. Works in a temporary repository.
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
git update-ref -d refs/remotes/origin/main
check 0 "no origin/main: a warning, not a failure"

if [ "$fails" -ne 0 ]; then
  echo "format_check_test: $fails failure(s)" >&2
  exit 1
fi
echo "format_check_test: ok"
