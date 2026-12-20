param(
    [string]$Confirmation,
    [string]$Repository,
    [string]$RunId,
    [string]$RunAttempt,
    [string]$MigrationTree
)

$ErrorActionPreference = 'Stop'

if ($Confirmation -ceq 'APPLY') {
    return
}

if ($Confirmation -cne 'APPLY-WITHOUT-VERIFIED-BACKUP' -or
    $Repository -cnotmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$' -or
    $RunId -cnotmatch '^[1-9][0-9]*$' -or
    $RunAttempt -cne '1' -or $MigrationTree -cne '030688447c06b1b67f44fd200253dd5fe50ad2a9') {
    throw 'Migration confirmation or the one-time backup waiver is invalid.'
}

$waiverRunId = & gh api "repos/$Repository/environments/development-migration/variables/MIGRATION_BACKUP_WAIVER_RUN_ID" --jq '.value'
if ($LASTEXITCODE -ne 0 -or $waiverRunId -cne $RunId) {
    throw 'The development-migration environment does not authorize this waiver run.'
}

Write-Output '::warning::Development migration approved without a verified restorable backup.'
