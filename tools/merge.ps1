# Squash-merges a pull request by plan/README.md, step 7, and nothing else.
# Checks: PR open, not a draft, base main, no check failing or running,
# "PR rules", "Changes" and "Secrets scan (gitleaks)" green, "Windows build" green or,
# for documents only, skipped.
# Message: "<title> (#N)" and the PR's "## Summary" section, attribution trailers removed.
# Review is NOT checked here: the session merges only after its review is done.
# After the merge only the REMOTE branch is deleted. Local branches and worktrees are never
# touched: that is step 8 (tools\cleanup.ps1) and the session that owns the worktree.
# Usage: powershell -File tools\merge.ps1 <PR number>
param([Parameter(Mandatory = $true)][int]$Number)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$OutputEncoding = [Text.Encoding]::UTF8
$attribution = '(?i)co-?authored[- ]by|anthropic|generated with|claude code|(^|[^./a-z_-])claude([^/a-z.]|[.]([^a-z]|$)|$)'

function Stop-Merge([string]$Message) {
  Write-Host "merge: $Message" -ForegroundColor Red
  exit 1
}

$pr = gh pr view $Number --json state,isDraft,headRefOid,headRefName,isCrossRepository,title,body,baseRefName,url | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not $pr) { Stop-Merge "gh pr view $Number failed" }
if ($pr.state -ne 'OPEN') { Stop-Merge "PR #$Number is $($pr.state)" }
if ($pr.isDraft) { Stop-Merge "PR #$Number is a draft" }
if ($pr.baseRefName -ne 'main') { Stop-Merge "PR #$Number targets $($pr.baseRefName), not main" }

# No branch protection here (private repository on the free GitHub plan), so GitHub has no
# "required" checks: the script itself demands that no check is failing, cancelled or running
# and that the three named ones are green. A skipped CI job counts as passed, which is why
# "Changes" (it decides what is skipped) must have passed itself and "Windows build" is
# looked at separately below.
# gh exits 8 while checks are running and 1 when one failed, still printing the JSON; any
# other failure prints none. Windows PowerShell 5.1 emits a parsed JSON array as one object,
# hence the ForEach-Object that unrolls it.
$json = (gh pr checks $Number --json name,bucket | Out-String).Trim()
if (-not $json) { Stop-Merge "gh pr checks $Number returned nothing (no checks yet, or gh failed)" }
$checks = @($json | ConvertFrom-Json | ForEach-Object { $_ })
if ($checks.Count -eq 0) { Stop-Merge 'no checks reported yet' }
$checks | ForEach-Object { '{0,-10} {1}' -f $_.bucket, $_.name } | Out-Host
$notGreen = @($checks | Where-Object { $_.bucket -notin 'pass', 'skipping' })
if ($notGreen.Count -gt 0) {
  Stop-Merge "checks not green: $(($notGreen | ForEach-Object { "$($_.name) ($($_.bucket))" }) -join ', ')"
}
foreach ($name in 'PR rules', 'Changes', 'Secrets scan (gitleaks)') {
  $found = @($checks | Where-Object { $_.name -eq $name })
  if ($found.Count -eq 0 -or ($found | Where-Object { $_.bucket -ne 'pass' })) {
    Stop-Merge "'$name' check is missing or not green"
  }
}
# The build may be missing (GitHub adds the job only when "Changes" ends) or skipped (also by
# a cancelled run): fine for documents only, which the classifier of CI decides here again.
# Git's own sh: it is not in the PATH of PowerShell. Any failure here means "code".
$build = @($checks | Where-Object { $_.name -eq 'Windows build' })
if ($build.Count -eq 0 -or ($build | Where-Object { $_.bucket -ne 'pass' })) {
  $sh = Join-Path (git --exec-path) '..\..\..\bin\sh.exe'
  $ownerRepo = $pr.url -replace '^https://[^/]+/([^/]+/[^/]+)/pull/\d+$', '$1'
  if ((& $sh "$PSScriptRoot/ci_changes.sh" pr $ownerRepo $Number) -ne 'code=false') {
    Stop-Merge "'Windows build' is missing or skipped, and the pull request is not documents only"
  }
}

$summary = ''
if ($pr.body -match '(?ms)^##+\s*Summary\s*\r?\n(.*?)(?=^##\s|\z)') { $summary = $Matches[1].Trim() }
if (-not $summary) { Stop-Merge "PR #$Number has an empty '## Summary' section" }
$summary = (($summary -split '\r?\n') | Where-Object { $_ -notmatch '(?i)^\s*co-authored-by:' }) -join "`n"
$subject = "$($pr.title) (#$Number)"
if ($subject -match $attribution -or $summary -match $attribution) {
  Stop-Merge 'title or Summary mentions Claude (CLAUDE.md): fix the PR description first'
}

$bodyFile = Join-Path ([IO.Path]::GetTempPath()) "clipforge-merge-$Number.txt"
[IO.File]::WriteAllText($bodyFile, $summary + "`n", (New-Object Text.UTF8Encoding $false))
try {
  # No --delete-branch: besides the remote branch it deletes the local one, and when that
  # branch is checked out in another linked worktree gh first runs "git worktree remove" on
  # it (gh 2.102, pkg/cmd/pr/merge/merge.go, deleteLocalBranch) - another session's folder.
  # The flag is spelled out as false so that gh never asks "Delete the branch locally?"
  # (it does in a terminal when the PR turns out to be merged already).
  gh pr merge $Number --squash --delete-branch=false --match-head-commit $pr.headRefOid --subject ($subject -replace '(\\*)"', '$1$1\"') --body-file $bodyFile
  if ($LASTEXITCODE -ne 0) { Stop-Merge 'gh pr merge failed (head changed or merge blocked)' }
} finally {
  Remove-Item $bodyFile -ErrorAction SilentlyContinue
}
Write-Host "merge: PR #$Number merged." -ForegroundColor Green

# The remote branch goes through the API, and only while it still points at the merged head:
# a branch somebody pushed to after the merge is kept. A failure here does not undo the
# merge, so it is a warning, not an error. The repository is taken from the PR's own URL
# (not from the folder's remotes) and the branch name is escaped segment by segment, so the
# request cannot land on another repository or another ref ("foo#bar" must not become "foo").
# A push that arrives between the read and the delete is not covered: the API has no
# "delete if still at <sha>".
$branch = $pr.headRefName
$kept = ''
$byHand = $false
if ($pr.isCrossRepository) {
  $kept = 'the PR comes from a fork'
} elseif ($pr.url -notmatch '^https://[^/]+/([^/]+)/([^/]+)/pull/\d+$') {
  $kept = "the repository could not be read from the PR URL ($($pr.url))"
  $byHand = $true
} else {
  $repo = "repos/$($Matches[1])/$($Matches[2])"
  $ref = 'heads/' + ((($branch -split '/') | ForEach-Object { [uri]::EscapeDataString($_) }) -join '/')
  $remoteSha = (gh api "$repo/git/ref/$ref" --jq '.object.sha' | Out-String).Trim()
  if ($LASTEXITCODE -ne 0) {
    $kept = 'it could not be read (already deleted?)'
  } elseif ($remoteSha -ne $pr.headRefOid) {
    $kept = "it moved to $remoteSha after the merge: look at the new commits first"
  } else {
    gh api -X DELETE "$repo/git/refs/$ref" | Out-Null
    if ($LASTEXITCODE -ne 0) { $kept = 'the delete request failed'; $byHand = $true }
  }
}
if ($kept) {
  Write-Host "merge: remote branch $branch NOT deleted: $kept." -ForegroundColor Yellow
  if ($byHand) { Write-Host "  To delete it by hand: git push origin --delete $branch" }
} else {
  Write-Host "merge: remote branch $branch deleted." -ForegroundColor Green
}
Write-Host 'merge: local branches and worktrees untouched. Next: step 8 (tools\cleanup.ps1).'
exit 0  # the merge succeeded; a failed gh call above must not leak its exit code
