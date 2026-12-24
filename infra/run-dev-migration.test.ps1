$ErrorActionPreference = 'Stop'
$script:migrationScript = Join-Path $PSScriptRoot 'run-dev-migration.ps1'
$confirmationScript = Join-Path $PSScriptRoot 'verify-dev-migration-confirmation.ps1'
$attestationScript = Join-Path $PSScriptRoot 'verify-dev-migration-attestation.ps1'
$image = 'ghcr.io/example/identity-migrate@sha256:' + ('a' * 64)
$revision = 'b' * 40

function global:gh {
    $global:attestationArgs = @($args)
    $global:LASTEXITCODE = $global:attestationExitCode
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
    $global:attestationExitCode = 0
    & $attestationScript -Image $image -Repository 'example/identity' -Revision $revision -Ref 'refs/heads/main'
    $expectedAttestation = @(
        'attestation', 'verify', "oci://$image", '--repo', 'example/identity',
        '--cert-identity', 'https://github.com/example/identity/.github/workflows/ci.yml@refs/heads/main',
        '--source-digest', $revision, '--source-ref', 'refs/heads/main', '--deny-self-hosted-runners'
    )
    if (($global:attestationArgs -join '|') -cne ($expectedAttestation -join '|')) {
        throw 'Migration attestation verification did not enforce the expected provenance.'
    }
    foreach ($case in @('image', 'owner', 'revision', 'ref', 'verification')) {
        $candidateImage = $image
        $candidateRevision = $revision
        $candidateRef = 'refs/heads/main'
        $global:attestationExitCode = 0
        if ($case -eq 'image') { $candidateImage = 'ghcr.io/example/identity-migrate:latest' }
        if ($case -eq 'owner') { $candidateImage = 'ghcr.io/other/identity-migrate@sha256:' + ('a' * 64) }
        if ($case -eq 'revision') { $candidateRevision = 'not-a-commit' }
        if ($case -eq 'ref') { $candidateRef = 'refs/heads/other' }
        if ($case -eq 'verification') { $global:attestationExitCode = 1 }
        $failed = $false
        try { & $attestationScript -Image $candidateImage -Repository 'example/identity' -Revision $candidateRevision -Ref $candidateRef }
        catch { $failed = $true }
        if (!$failed) { throw "The $case attestation failure was not rejected." }
    }

    & $confirmationScript -Confirmation 'APPLY'
    foreach ($candidate in @('apply', '', 'APPLY-WITHOUT-VERIFIED-BACKUP')) {
        $failed = $false
        try { & $confirmationScript -Confirmation $candidate }
        catch { $failed = $true }
        if (!$failed) { throw 'An invalid migration confirmation must be rejected.' }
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
    Remove-Variable attestationArgs, attestationExitCode -Scope Global -ErrorAction SilentlyContinue
}
