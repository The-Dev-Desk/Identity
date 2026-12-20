param(
    [string]$Confirmation,
    [string]$RunNumber,
    [string]$RunAttempt,
    [string]$MigrationTree
)

$ErrorActionPreference = 'Stop'

if ($Confirmation -ceq 'APPLY') {
    return
}

if ($Confirmation -cne 'APPLY-WITHOUT-VERIFIED-BACKUP' -or
    $RunNumber -cne '9' -or
    $RunAttempt -cne '1' -or $MigrationTree -cne '030688447c06b1b67f44fd200253dd5fe50ad2a9') {
    throw 'Migration confirmation or the one-time backup waiver is invalid.'
}

Write-Output '::warning::Development migration approved without a verified restorable backup.'
