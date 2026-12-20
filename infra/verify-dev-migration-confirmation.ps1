param(
    [string]$Confirmation,
    [string]$WaiverRunId,
    [string]$RunId,
    [string]$RunAttempt,
    [string]$MigrationTree
)

$ErrorActionPreference = 'Stop'

if ($Confirmation -ceq 'APPLY') {
    return
}

if ($Confirmation -cne 'APPLY-WITHOUT-VERIFIED-BACKUP' -or
    $RunId -cnotmatch '^[1-9][0-9]*$' -or $WaiverRunId -cne $RunId -or
    $RunAttempt -cne '1' -or $MigrationTree -cne '030688447c06b1b67f44fd200253dd5fe50ad2a9') {
    throw 'Migration confirmation or the one-time backup waiver is invalid.'
}

Write-Output '::warning::Development migration approved without a verified restorable backup.'
