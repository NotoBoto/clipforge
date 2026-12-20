# Squash-merges a pull request by plan/README.md, step 7, and nothing else.
# Checks: PR open, not a draft, base main, no check failing or running,
# "PR rules", "Changes" and "Secrets scan (gitleaks)" green.
# Message: "<title> (#N)" and the PR's "## Summary" section, attribution trailers removed.
# Review is NOT checked here: the session merges only after its review is done.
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

$pr = gh pr view $Number --json state,isDraft,headRefOid,title,body,baseRefName | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not $pr) { Stop-Merge "gh pr view $Number failed" }
if ($pr.state -ne 'OPEN') { Stop-Merge "PR #$Number is $($pr.state)" }
if ($pr.isDraft) { Stop-Merge "PR #$Number is a draft" }
if ($pr.baseRefName -ne 'main') { Stop-Merge "PR #$Number targets $($pr.baseRefName), not main" }

# No branch protection here (private repository on the free GitHub plan), so GitHub has no
# "required" checks: the script itself demands that no check is failing, cancelled or running
# and that the three named ones are green. A skipped CI job counts as passed, which is why
# "Changes" (it decides what is skipped) must have passed itself.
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
  gh pr merge $Number --squash --delete-branch --match-head-commit $pr.headRefOid --subject ($subject -replace '(\\*)"', '$1$1\"') --body-file $bodyFile
  if ($LASTEXITCODE -ne 0) { Stop-Merge 'gh pr merge failed (head changed or merge blocked)' }
} finally {
  Remove-Item $bodyFile -ErrorAction SilentlyContinue
}
Write-Host "merge: PR #$Number merged, remote branch deleted. Next: step 8 (tools\cleanup.ps1)." -ForegroundColor Green
