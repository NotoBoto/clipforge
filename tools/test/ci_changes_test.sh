#!/bin/sh
# Self-test of tools/ci_changes.sh (run by the "Changes" job of ci.yml and by hand):
#   sh tools/test/ci_changes_test.sh
set -u
script="$(dirname "$0")/../ci_changes.sh"
fails=0

# check <expected: true|false> <file>...
check() {
  want="code=$1"
  shift
  got=$(printf '%s\n' "$@" | sh "$script" classify 2>/dev/null)
  if [ "$got" != "$want" ]; then
    echo "FAIL: want $want, got '$got' for: $*" >&2
    fails=$((fails + 1))
  fi
}

# Documents only.
check false plan/PROGRESS.md
check false plan/README.md docs/CONCEPT.md README.md CLAUDE.md
check false docs/INVARIANTS.md docs/design/screens/queue.png
check false .claude/agents/reviewer.md tools/README.md

# Specifications are read by the trace tool and by tests.
check true docs/PIPELINE_SPEC.md
check true plan/PROGRESS.md docs/PUBLISHING_SPEC.md

# Code, also next to documents and under look-alike names.
check true plan/PROGRESS.md src/ClipForge.Core/Clip.cs
check true tools/pr_rules.sh
check true .github/workflows/ci.yml
check true .githooks/pre-push
check true .claude/settings.json
check true plan/PROGRESS.md ClipForge.slnx
check true global.json
check true Directory.Build.props
check true .gitignore
check true tests/ClipForge.Engine.Tests/ProductTests.cs
check true src/README.md
check true app/README.md
check true docs.md/x.cs
check true plans/x.py
check true README.md.py
check true src/ClipForge.App/assets/NOTICE.md
check true assets/README.md

# Doubt: nothing listed, a name quoted by git.
check true ''
check true '"docs/a\nb.md"'

# An unknown event and a missing commit run everything.
[ "$(sh "$script" event schedule 2>/dev/null)" = code=true ] || { echo "FAIL: unknown event" >&2; fails=$((fails + 1)); }
[ "$(sh "$script" event workflow_dispatch 2>/dev/null)" = code=true ] || { echo "FAIL: workflow_dispatch" >&2; fails=$((fails + 1)); }
[ "$(sh "$script" event push 0000000000000000000000000000000000000000 2>/dev/null)" = code=true ] || { echo "FAIL: push without before" >&2; fails=$((fails + 1)); }
# A pull request into another branch never skips: its head can hold code main has not built.
[ "$(sh "$script" event pull_request stage-00-x 2>/dev/null)" = code=true ] || { echo "FAIL: pull request, base not main" >&2; fails=$((fails + 1)); }
[ "$(sh "$script" event pull_request 2>/dev/null)" = code=true ] || { echo "FAIL: pull request, no base" >&2; fails=$((fails + 1)); }
[ "$(sh "$script" event push 2>/dev/null)" = code=true ] || { echo "FAIL: push, empty before" >&2; fails=$((fails + 1)); }
[ "$(sh "$script" diff no-such-commit HEAD 2>/dev/null)" = code=true ] || { echo "FAIL: missing commit" >&2; fails=$((fails + 1)); }

if [ "$fails" -ne 0 ]; then
  echo "ci_changes_test: $fails failure(s)" >&2
  exit 1
fi
echo "ci_changes_test: ok"
