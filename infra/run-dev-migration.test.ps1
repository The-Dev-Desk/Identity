$ErrorActionPreference = 'Stop'
$script:migrationScript = Join-Path $PSScriptRoot 'run-dev-migration.ps1'
$confirmationScript = Join-Path $PSScriptRoot 'verify-dev-migration-confirmation.ps1'
$image = 'ghcr.io/example/identity-migrate@sha256:' + ('a' * 64)

function global:gh {
    if ($args[0] -cne 'api' -or $args[1] -cne 'repos/The-Dev-Desk/identity/environments/development-migration/variables/MIGRATION_BACKUP_WAIVER_RUN_ID') {
        throw 'The waiver must be read from the development-migration environment.'
    }
    $global:LASTEXITCODE = if ($global:confirmationMock.apiFailure) { 1 } else { 0 }
    if (!$global:confirmationMock.apiFailure) { return $global:confirmationMock.waiverRunId }
}

function global:az {
    $global:LASTEXITCODE = 0
    $command = $args[0..2] -join ' '
    if ($command -eq 'containerapp job show') {
        return @{
            trigger = $global:migrationMock.trigger
            parallelism = 1
            completions = 1
            retries = 0
            containers = @(@{ name = 'migrate'; image = if ($global:migrationMock.updated) { $global:migrationMock.image } else { 'old' }; command = @(); args = @() })
            init = @()
        } | ConvertTo-Json -Depth 10 -Compress
    }
    if ($command -eq 'containerapp job execution' -and $args[3] -eq 'list') {
        return ConvertTo-Json -InputObject @($global:migrationMock.existing) -Compress
    }
    if ($command -eq 'containerapp job start') {
        $global:migrationMock.started = $true
        if ($args -contains '--image') { throw 'Starting with an image override loses job configuration.' }
        return 'migration--test'
    }
    if ($command -eq 'containerapp job update') {
        if ($args -notcontains $global:migrationMock.image) { throw 'Expected immutable image was not supplied.' }
        $global:migrationMock.updated = $true
        return
    }
    if ($command -eq 'containerapp job execution' -and $args[3] -eq 'show') {
        return $global:migrationMock.status
    }
    throw "Unexpected Azure CLI command: $command"
}

function Reset-Mock {
    $global:migrationMock = @{ image = $image; trigger = 'Manual'; existing = @(); status = 'Succeeded'; started = $false; updated = $false }
}

try {
    $tree = git -C $PSScriptRoot rev-parse 'HEAD:src/Identity.Infrastructure/Persistence/Database/Migrations'
    if ($LASTEXITCODE -ne 0) { throw 'Could not identify the checked-out migration tree.' }
    $confirmation = @{
        Confirmation = 'APPLY-WITHOUT-VERIFIED-BACKUP'
        Repository = 'The-Dev-Desk/identity'
        RunId = '123'
        RunAttempt = '1'
        MigrationTree = $tree
    }
    $global:confirmationMock = @{ waiverRunId = '123'; apiFailure = $false }
    & $confirmationScript @confirmation
    & $confirmationScript -Confirmation 'APPLY'
    foreach ($case in @('confirmation', 'missing-waiver', 'wrong-run', 'invalid-run', 'retry', 'different-tree')) {
        $candidate = $confirmation.Clone()
        $global:confirmationMock = @{ waiverRunId = '123'; apiFailure = $false }
        switch ($case) {
            'confirmation' { $candidate.Confirmation = 'apply' }
            'missing-waiver' { $global:confirmationMock.apiFailure = $true }
            'wrong-run' { $global:confirmationMock.waiverRunId = '124' }
            'invalid-run' { $candidate.RunId = 'abc'; $global:confirmationMock.waiverRunId = 'abc' }
            'retry' { $candidate.RunAttempt = '2' }
            'different-tree' { $candidate.MigrationTree = 'different' }
        }
        $failed = $false
        try { & $confirmationScript @candidate }
        catch { $failed = $true }
        if (!$failed) { throw "The $case confirmation must be rejected." }
    }

    Reset-Mock
    & $script:migrationScript -ResourceGroup test -JobName test-job -Image $image
    if (!$global:migrationMock.updated -or !$global:migrationMock.started) { throw 'The migration image was not updated and started.' }

    foreach ($case in @('image', 'trigger', 'active', 'failed')) {
        Reset-Mock
        $candidate = $image
        if ($case -eq 'image') { $candidate = 'ghcr.io/example/identity-migrate:latest' }
        if ($case -eq 'trigger') { $global:migrationMock.trigger = 'Schedule' }
        if ($case -eq 'active') { $global:migrationMock.existing = @('Running') }
        if ($case -eq 'failed') { $global:migrationMock.status = 'Failed' }
        $failed = $false
        try {
            & $script:migrationScript -ResourceGroup test -JobName test-job -Image $candidate
        }
        catch {
            $failed = $true
        }
        if (!$failed) { throw "The $case failure was not rejected." }
        if ($case -ne 'failed' -and ($global:migrationMock.started -or $global:migrationMock.updated)) { throw "The $case failure changed the migration job." }
    }
    Write-Output 'Development migration safeguards passed.'
}
finally {
    Remove-Item Function:\az
    Remove-Item Function:\gh
    Remove-Variable migrationMock -Scope Global
    Remove-Variable confirmationMock -Scope Global
}
