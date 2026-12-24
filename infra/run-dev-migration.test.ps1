$ErrorActionPreference = 'Stop'
$script:migrationScript = Join-Path $PSScriptRoot 'run-dev-migration.ps1'
$confirmationScript = Join-Path $PSScriptRoot 'verify-dev-migration-confirmation.ps1'
$attestationScript = Join-Path $PSScriptRoot 'verify-dev-migration-attestation.ps1'
$image = 'ghcr.io/example/identity-migrate@sha256:' + ('a' * 64)
$revision = 'b' * 40
$identity = '/subscriptions/sub/resourceGroups/rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/migrate'
$originalGitHubRef = $env:GITHUB_REF
$originalGitHubSha = $env:GITHUB_SHA
$originalGitHubRepository = $env:GITHUB_REPOSITORY
$originalGitHubRunId = $env:GITHUB_RUN_ID
$originalGitHubRunAttempt = $env:GITHUB_RUN_ATTEMPT

function global:gh {
    if ($args[0] -eq 'api') {
        $global:LASTEXITCODE = 0
        if ($args[1] -like '*/git/ref/heads/main') {
            $global:migrationMock.calls += 'gh main'
            return $global:migrationMock.head
        }
        if ($args[1] -like '*/environments/development-migration') {
            $global:migrationMock.calls += 'gh environment'
            return $global:migrationMock.environment
        }
        if ($args[1] -like '*/actions/runs/*/approvals') {
            $global:migrationMock.calls += 'gh approvals'
            return $global:migrationMock.approvals
        }
        throw 'Unexpected GitHub API call.'
    }
    $global:attestationArgs = @($args)
    $global:LASTEXITCODE = $global:attestationExitCode
}

function global:az {
    $global:LASTEXITCODE = 0
    $command = $args[0..2] -join ' '
    $global:migrationMock.calls += "az $command"
    if ($command -eq 'containerapp job show') {
        $queryIndex = [array]::IndexOf($args, '--query')
        $expectedQuery = '{id:id,location:location,environmentId:properties.environmentId,workloadProfileName:properties.workloadProfileName,identity:identity,configuration:properties.configuration,template:properties.template}'
        if ($queryIndex -lt 0 -or $args[$queryIndex + 1] -cne $expectedQuery) { throw 'The reviewed job query is incomplete.' }
        return $global:migrationMock.job | ConvertTo-Json -Depth 100 -Compress
    }
    if ($command -eq 'containerapp job execution' -and $args[3] -eq 'list') {
        if ($args -contains '--query') { throw 'Execution projection must not discard missing statuses.' }
        if ($global:migrationMock.changeAfterList) {
            $global:migrationMock.job.template.containers[0].env[1].value = 'false'
        }
        if ($global:migrationMock.moveMainAfterList) {
            $global:migrationMock.head = 'c' * 40
        }
        if ($global:migrationMock.invalidList) { return '{}' }
        return ConvertTo-Json -InputObject @($global:migrationMock.existing) -Depth 10 -Compress
    }
    if ($command -eq 'containerapp job start') {
        $global:migrationMock.started = $true
        if ($args -contains '--image') { throw 'Starting with an image override loses job configuration.' }
        return 'migration--test'
    }
    if ($command -eq 'containerapp job execution' -and $args[3] -eq 'show') {
        if ($global:migrationMock.firstStatus) {
            $first = $global:migrationMock.firstStatus
            $global:migrationMock.firstStatus = ''
            return $first
        }
        return $global:migrationMock.status
    }
    throw "Unexpected Azure CLI command: $command"
}

function Reset-Mock {
    $job = @{
        id = '/subscriptions/sub/resourceGroups/rg/providers/Microsoft.App/jobs/test-job'
        location = 'westus3'
        environmentId = '/subscriptions/sub/resourceGroups/rg/providers/Microsoft.App/managedEnvironments/env'
        workloadProfileName = 'Consumption'
        identity = @{ type = 'UserAssigned'; userAssignedIdentities = @{ $identity = @{} } }
        configuration = @{
            triggerType = 'Manual'
            manualTriggerConfig = @{ parallelism = 1; replicaCompletionCount = 1 }
            replicaRetryLimit = 0
            replicaTimeout = 1800
            registries = @(@{ server = 'ghcr.io'; username = 'reader'; passwordSecretRef = 'registry-password' })
            secrets = @(
                @{ name = 'registry-password'; identity = $identity; keyVaultUrl = 'https://test-vault.vault.azure.net/secrets/registry/0123456789abcdef0123456789abcdef' },
                @{ name = 'migration-connection'; identity = $identity; keyVaultUrl = 'https://test-vault.vault.azure.net/secrets/connection/0123456789abcdef0123456789abcdef' }
            )
        }
        template = @{
            containers = @(@{
                name = 'migrate'; image = $image; command = @(); args = @()
                env = @(
                    @{ name = 'IDENTITY_MIGRATION_CONNECTION'; secretRef = 'migration-connection' },
                    @{ name = 'IDENTITY_MIGRATION_REQUIRE_VERIFY_FULL'; value = 'true' }
                )
            })
            initContainers = @()
        }
    } | ConvertTo-Json -Depth 100 -Compress | ConvertFrom-Json
    $global:migrationMock = @{
        job = $job; head = $revision; existing = @(); status = 'Succeeded'; firstStatus = ''
        environment = '{"id":99,"protection_rules":[{"type":"required_reviewers","reviewers":[{"type":"User","reviewer":{"id":42}}]}]}'
        approvals = '[{"state":"approved","user":{"id":42,"login":"reviewer"},"environments":[{"id":99,"name":"development-migration"}]}]'
        started = $false; changeAfterList = $false; invalidList = $false; moveMainAfterList = $false; calls = @()
    }
}

function Get-MockJobHash {
    $json = $global:migrationMock.job | ConvertTo-Json -Depth 100 -Compress
    return [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($json))).ToLowerInvariant()
}

function global:Start-Sleep { param($Seconds) }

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

    $env:GITHUB_REF = 'refs/heads/main'
    $env:GITHUB_SHA = $revision
    $env:GITHUB_REPOSITORY = 'example/identity'
    $env:GITHUB_RUN_ID = '123'
    $env:GITHUB_RUN_ATTEMPT = '1'
    Reset-Mock
    $hash = Get-MockJobHash
    & $script:migrationScript -ResourceGroup test -JobName test-job -Image $image -TrustedImage $image -TrustedJobSha256 $hash -MigrationIdentity $identity
    if (!$global:migrationMock.started) { throw 'The reviewed migration job was not started.' }
    $startIndex = [array]::IndexOf($global:migrationMock.calls, 'az containerapp job start')
    if ($startIndex -lt 4 -or $global:migrationMock.calls[$startIndex - 1] -cne 'gh main' -or
        $global:migrationMock.calls[$startIndex - 2] -cne 'gh approvals' -or
        $global:migrationMock.calls[$startIndex - 3] -cne 'gh environment' -or
        $global:migrationMock.calls[$startIndex - 4] -cne 'az containerapp job show') {
        throw 'The job and main revision must be rechecked immediately before start.'
    }

    Reset-Mock
    $global:migrationMock.existing = @(@{ properties = @{ status = 'Succeeded' } }, @{ properties = @{ status = 'Failed' } })
    $hash = Get-MockJobHash
    & $script:migrationScript -ResourceGroup test -JobName test-job -Image $image -TrustedImage $image -TrustedJobSha256 $hash -MigrationIdentity $identity
    if (!$global:migrationMock.started) { throw 'Known terminal executions must not block a reviewed migration.' }

    Reset-Mock
    $global:migrationMock.firstStatus = 'Unknown'
    $hash = Get-MockJobHash
    & $script:migrationScript -ResourceGroup test -JobName test-job -Image $image -TrustedImage $image -TrustedJobSha256 $hash -MigrationIdentity $identity
    if (!$global:migrationMock.started -or $global:migrationMock.firstStatus) { throw 'Unknown execution status must be polled until a terminal status.' }

    foreach ($case in @('image', 'job-image', 'hash', 'trigger', 'timeout', 'identity', 'secret', 'secret-identity', 'missing-secret', 'environment', 'extra-environment', 'command', 'init', 'active', 'missing-status', 'invalid-list', 'race', 'main-moved', 'reviewer', 'approval', 'wrong-approver', 'wrong-approval-environment', 'rerun', 'failed')) {
        Reset-Mock
        $env:GITHUB_RUN_ATTEMPT = '1'
        $candidateImage = $image
        if ($case -eq 'image') { $candidateImage = 'ghcr.io/example/identity-migrate:latest' }
        if ($case -eq 'job-image') { $global:migrationMock.job.template.containers[0].image = 'ghcr.io/example/identity-migrate@sha256:' + ('c' * 64) }
        if ($case -eq 'trigger') { $global:migrationMock.job.configuration.triggerType = 'Schedule' }
        if ($case -eq 'timeout') { $global:migrationMock.job.configuration.replicaTimeout = 3600 }
        if ($case -eq 'identity') { $global:migrationMock.job.identity.type = 'SystemAssigned' }
        if ($case -eq 'secret') { $global:migrationMock.job.configuration.secrets[0].keyVaultUrl = 'https://test-vault.vault.azure.net/secrets/registry' }
        if ($case -eq 'secret-identity') { $global:migrationMock.job.configuration.secrets[0].identity = '/other' }
        if ($case -eq 'missing-secret') { $global:migrationMock.job.configuration.secrets = @($global:migrationMock.job.configuration.secrets[0]) }
        if ($case -eq 'environment') { $global:migrationMock.job.template.containers[0].env[1].value = 'false' }
        if ($case -eq 'extra-environment') { $global:migrationMock.job.template.containers[0].env += [pscustomobject]@{ name = 'OTHER'; value = 'value' } }
        if ($case -eq 'command') { $global:migrationMock.job.template.containers[0].command = @('/bin/sh') }
        if ($case -eq 'init') { $global:migrationMock.job.template.initContainers = @([pscustomobject]@{ name = 'unexpected' }) }
        if ($case -eq 'active') { $global:migrationMock.existing = @(@{ properties = @{ status = 'Running' } }) }
        if ($case -eq 'missing-status') { $global:migrationMock.existing = @(@{ properties = @{} }) }
        if ($case -eq 'invalid-list') { $global:migrationMock.invalidList = $true }
        if ($case -eq 'race') { $global:migrationMock.changeAfterList = $true }
        if ($case -eq 'main-moved') { $global:migrationMock.moveMainAfterList = $true }
        if ($case -eq 'reviewer') { $global:migrationMock.environment = '{"id":99,"protection_rules":[]}' }
        if ($case -eq 'approval') { $global:migrationMock.approvals = '[]' }
        if ($case -eq 'wrong-approver') { $global:migrationMock.approvals = '[{"state":"approved","user":{"id":43,"login":"other"},"environments":[{"id":99,"name":"development-migration"}]}]' }
        if ($case -eq 'wrong-approval-environment') { $global:migrationMock.approvals = '[{"state":"approved","user":{"id":42,"login":"reviewer"},"environments":[{"id":100,"name":"development-migration"}]}]' }
        if ($case -eq 'rerun') { $env:GITHUB_RUN_ATTEMPT = '2' }
        if ($case -eq 'failed') { $global:migrationMock.status = 'Failed' }
        $hash = Get-MockJobHash
        if ($case -eq 'hash') { $hash = 'c' * 64 }
        $failed = $false
        try {
            & $script:migrationScript -ResourceGroup test -JobName test-job -Image $candidateImage -TrustedImage $image -TrustedJobSha256 $hash -MigrationIdentity $identity
        }
        catch {
            $failed = $true
        }
        if (!$failed) { throw "The $case failure was not rejected." }
        if ($case -ne 'failed' -and $global:migrationMock.started) { throw "The $case failure started the migration job." }
    }
    Write-Output 'Development migration safeguards passed.'
}
finally {
    Remove-Item Function:\az
    Remove-Item Function:\gh
    Remove-Item Function:\Start-Sleep
    $env:GITHUB_REF = $originalGitHubRef
    $env:GITHUB_SHA = $originalGitHubSha
    $env:GITHUB_REPOSITORY = $originalGitHubRepository
    $env:GITHUB_RUN_ID = $originalGitHubRunId
    $env:GITHUB_RUN_ATTEMPT = $originalGitHubRunAttempt
    Remove-Variable migrationMock -Scope Global
    Remove-Variable attestationArgs, attestationExitCode -Scope Global -ErrorAction SilentlyContinue
}
