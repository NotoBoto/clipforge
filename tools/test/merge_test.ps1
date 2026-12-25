# Self-test of the "Windows build" rule of tools/merge.ps1, with a stand-in for gh: nothing
# real is read or merged. Run by the "Windows build" job of ci.yml and by hand:
#   powershell -File tools\test\merge_test.ps1
$ErrorActionPreference = 'Stop'
$script:fails = 0
$tmp = Join-Path ([IO.Path]::GetTempPath()) "clipforge-merge-test-$PID"
New-Item -ItemType Directory $tmp | Out-Null

# For merge.ps1 gh is this function; for the sh it starts, the file "gh" first in PATH.
function gh {
  $global:LASTEXITCODE = 0
  switch ("$($args[0]) $($args[1])") {
    'pr view' { '{"state":"OPEN","isDraft":false,"headRefOid":"abc","headRefName":"stage-00-x","isCrossRepository":true,"title":"T","body":"## Summary\n\ntext","baseRefName":"main","url":"https://github.com/o/r/pull/1"}' }
    'pr checks' { $global:fakeChecks }
    'pr merge' { $global:fakeMerged = $true }
    default { throw "unexpected call: gh $args" }
  }
}
$stub = "#!/bin/sh`ncase `"`$*`" in *repos/o/r/pulls/1/files*) cat `"`$FAKE_FILES`" ;; *) exit 1 ;; esac`n"
[IO.File]::WriteAllText("$tmp\gh", $stub)

# $build: the bucket of "Windows build", empty when the check is not listed;
# $files: the changed files, $null when gh cannot list them.
function Test-Merge([bool]$Want, [string]$Build, [string[]]$Files) {
  $list = @('PR rules', 'Changes', 'Secrets scan (gitleaks)' | ForEach-Object { "{`"name`":`"$_`",`"bucket`":`"pass`"}" })
  if ($Build) { $list += "{`"name`":`"Windows build`",`"bucket`":`"$Build`"}" }
  $global:fakeChecks = "[$($list -join ',')]"
  $global:fakeMerged = $false
  Remove-Item "$tmp\files" -ErrorAction SilentlyContinue
  if ($Files) { [IO.File]::WriteAllText("$tmp\files", ($Files -join "`n") + "`n") }
  & "$PSScriptRoot\..\merge.ps1" 1 6>$null | Out-Null
  if ($global:fakeMerged -ne $Want -or ($LASTEXITCODE -eq 0) -ne $Want) {
    Write-Host "FAIL: want merged=$Want, got $global:fakeMerged (exit $LASTEXITCODE): build '$Build', files '$Files'"
    $script:fails++
  }
}

$path = $env:PATH
try {
  $env:PATH = "$tmp;$path"
  $env:FAKE_FILES = "$tmp\files"
  $code = 'docs/CONCEPT.md', 'src/ClipForge.Engine/Product.cs'
  $docs = 'docs/CONCEPT.md', 'README.md'
  Test-Merge $true 'pass' $code
  Test-Merge $false '' $code
  Test-Merge $false 'skipping' $code
  Test-Merge $false 'fail' $code
  Test-Merge $false 'pending' $docs
  Test-Merge $true 'skipping' $docs
  Test-Merge $true '' $docs
  Test-Merge $false 'skipping' $null
} finally {
  $env:PATH = $path
  Remove-Item -Recurse -Force $tmp
}
if ($script:fails) { Write-Host "merge_test: $script:fails failure(s)"; exit 1 }
Write-Host 'merge_test: ok'
exit 0
