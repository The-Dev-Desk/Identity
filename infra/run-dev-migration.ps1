param(
    [Parameter(Mandatory)][string]$ResourceGroup,
    [Parameter(Mandatory)][string]$JobName,
    [Parameter(Mandatory)][string]$Image,
    [Parameter(Mandatory)][string]$TrustedImage,
    [Parameter(Mandatory)][string]$TrustedJobSha256,
    [Parameter(Mandatory)][string]$MigrationIdentity
)

$ErrorActionPreference = 'Stop'
$jobArguments = @('--resource-group', $ResourceGroup, '--name', $JobName)
$jobQuery = '{id:id,location:location,environmentId:properties.environmentId,workloadProfileName:properties.workloadProfileName,identity:identity,configuration:properties.configuration,template:properties.template}'

function Invoke-AzureCli {
    param([string[]]$Arguments)

    $result = & az @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Azure CLI failed: az $($Arguments[0..2] -join ' ')"
    }

    return ($result -join "`n")
}

function Assert-CurrentMain {
    if ($env:GITHUB_REF -cne 'refs/heads/main' -or $env:GITHUB_SHA -cnotmatch '^[a-f0-9]{40}$' -or
        $env:GITHUB_REPOSITORY -cnotmatch '^[A-Za-z0-9-]+/[A-Za-z0-9_.-]+$' -or
        $env:GITHUB_RUN_ID -cnotmatch '^[1-9][0-9]*$' -or $env:GITHUB_RUN_ATTEMPT -cne '1') {
        throw 'The migration must be a first-attempt run from the current main revision.'
    }
    $environmentJson = & gh api "repos/$env:GITHUB_REPOSITORY/environments/development-migration"
    if ($LASTEXITCODE -ne 0) { throw 'Unable to verify the migration environment.' }
    try { $environment = ConvertFrom-Json -InputObject ($environmentJson -join "`n") } catch { throw 'GitHub returned an invalid migration environment.' }
    $reviewers = @($environment.protection_rules | Where-Object { $_.type -ceq 'required_reviewers' } |
        ForEach-Object { $_.reviewers } | Where-Object { $_.type -ceq 'User' -and $_.reviewer.id -is [ValueType] -and $_.reviewer.id -gt 0 })
    if ($reviewers.Count -eq 0 -or $environment.id -isnot [ValueType] -or $environment.id -le 0) {
        throw 'The migration environment requires an individually configured reviewer.'
    }
    $approvalsJson = & gh api "repos/$env:GITHUB_REPOSITORY/actions/runs/$env:GITHUB_RUN_ID/approvals"
    if ($LASTEXITCODE -ne 0) { throw 'Unable to verify migration approval.' }
    $approvalText = $approvalsJson -join "`n"
    try { $approvals = ConvertFrom-Json -InputObject $approvalText } catch { throw 'GitHub returned invalid migration approvals.' }
    $approved = @($approvals | Where-Object {
        $_.state -ceq 'approved' -and $_.user.login -and $_.user.id -in @($reviewers.reviewer.id) -and
        @($_.environments | Where-Object { $_.id -eq $environment.id -and $_.name -ceq 'development-migration' }).Count -gt 0
    })
    if ($approvalText.Trim() -notmatch '^\[' -or $approved.Count -eq 0) {
        throw 'A recorded approval by a configured reviewer is required.'
    }
    $head = & gh api "repos/$env:GITHUB_REPOSITORY/git/ref/heads/main" --jq '.object.sha'
    if ($LASTEXITCODE -ne 0 -or $head -cne $env:GITHUB_SHA) {
        throw 'Unable to verify current main, or main moved after image review.'
    }
}

function Assert-ReviewedJob {
    $json = Invoke-AzureCli -Arguments (@('containerapp', 'job', 'show') + $jobArguments + @('--query', $jobQuery, '--output', 'json'))
    try { $job = ConvertFrom-Json -InputObject $json } catch { throw 'Azure returned an invalid migration job.' }
    $canonical = $job | ConvertTo-Json -Depth 100 -Compress
    $hash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($canonical))).ToLowerInvariant()
    if ($hash -cne $TrustedJobSha256) { throw 'The migration job differs from the reviewed configuration.' }

    $configuration = $job.configuration
    $identities = @($job.identity.userAssignedIdentities.PSObject.Properties.Name)
    $containers = @($job.template.containers | Where-Object { $null -ne $_ })
    $registries = @($configuration.registries | Where-Object { $null -ne $_ })
    $secrets = @($configuration.secrets | Where-Object { $null -ne $_ })
    $connection = @($secrets | Where-Object { $_.name -ceq 'migration-connection' })
    $registrySecret = @($secrets | Where-Object { $_.name -ceq 'registry-password' })
    if ($configuration.triggerType -cne 'Manual' -or $configuration.manualTriggerConfig.parallelism -ne 1 -or
        $configuration.manualTriggerConfig.replicaCompletionCount -ne 1 -or $configuration.replicaRetryLimit -ne 0 -or
        $configuration.replicaTimeout -ne 1800 -or $job.identity.type -cne 'UserAssigned' -or
        $identities.Count -ne 1 -or $identities[0] -ine $MigrationIdentity -or
        $registries.Count -ne 1 -or $registries[0].server -cne 'ghcr.io' -or
        [string]::IsNullOrWhiteSpace($registries[0].username) -or $registries[0].passwordSecretRef -cne 'registry-password' -or
        -not [string]::IsNullOrEmpty($registries[0].identity) -or
        $secrets.Count -ne 2 -or $connection.Count -ne 1 -or $registrySecret.Count -ne 1 -or
        $containers.Count -ne 1 -or $containers[0].name -cne 'migrate' -or $containers[0].image -cne $Image -or
        @($job.template.initContainers | Where-Object { $null -ne $_ }).Count -ne 0 -or
        @($containers[0].command | Where-Object { $null -ne $_ }).Count -ne 0 -or
        @($containers[0].args | Where-Object { $null -ne $_ }).Count -ne 0) {
        throw 'The migration job does not meet the reviewed identity, image, registry, and execution invariants.'
    }
    foreach ($secret in $secrets) {
        if ($secret.identity -ine $MigrationIdentity -or
            $secret.keyVaultUrl -cnotmatch '^https://[a-z0-9-]{3,24}\.vault\.azure\.net/secrets/[a-zA-Z0-9-]+/[a-fA-F0-9]{32}$' -or
            -not [string]::IsNullOrEmpty($secret.value)) {
            throw 'The migration job requires two versioned Key Vault references using its migration identity.'
        }
    }
    $envVars = @($containers[0].env | Where-Object { $null -ne $_ })
    $connectionEnv = @($envVars | Where-Object { $_.name -ceq 'IDENTITY_MIGRATION_CONNECTION' })
    $tlsEnv = @($envVars | Where-Object { $_.name -ceq 'IDENTITY_MIGRATION_REQUIRE_VERIFY_FULL' })
    if ($envVars.Count -ne 2 -or $connectionEnv.Count -ne 1 -or $tlsEnv.Count -ne 1 -or
        $connectionEnv[0].secretRef -cne 'migration-connection' -or
        -not [string]::IsNullOrEmpty($connectionEnv[0].value) -or
        $tlsEnv[0].value -cne 'true' -or -not [string]::IsNullOrEmpty($tlsEnv[0].secretRef)) {
        throw 'The migration job must use its versioned connection secret and verified TLS.'
    }
}

if ($Image -cnotmatch '^ghcr\.io/[a-z0-9._-]+/identity-migrate@sha256:[a-f0-9]{64}$' -or
    $Image -cne $TrustedImage -or $TrustedJobSha256 -cnotmatch '^[a-f0-9]{64}$' -or
    $MigrationIdentity -inotmatch '^/subscriptions/[^/]+/resourcegroups/[^/]+/providers/microsoft\.managedidentity/userassignedidentities/[^/]+$') {
    throw 'The independently reviewed migration image, job hash, and managed identity are required.'
}

Assert-CurrentMain
Assert-ReviewedJob
$executions = Invoke-AzureCli -Arguments (@('containerapp', 'job', 'execution', 'list') + $jobArguments + @(
    '--output', 'json'
))
try { $executionList = @(ConvertFrom-Json -InputObject $executions) } catch { throw 'Azure returned an invalid execution list.' }
if ($executions.Trim() -notmatch '^\[' -or @($executionList | Where-Object { $_.properties.status -cnotin @('Succeeded', 'Failed', 'Stopped') }).Count -ne 0) {
    throw 'Another migration execution may still be active; inspect it before proceeding.'
}

Assert-ReviewedJob
Assert-CurrentMain
$execution = Invoke-AzureCli -Arguments (@('containerapp', 'job', 'start') + $jobArguments + @('--query', 'name', '--output', 'tsv'))
if ($execution -cnotmatch '^[a-z0-9][a-z0-9-]*$') {
    throw 'Azure did not return a valid execution name; inspect the job before retrying.'
}

$deadline = [DateTime]::UtcNow.AddMinutes(35)
do {
    $status = Invoke-AzureCli -Arguments (@('containerapp', 'job', 'execution', 'show') + $jobArguments + @(
        '--job-execution-name', $execution, '--query', 'properties.status', '--output', 'tsv'
    ))
    if ($status -ceq 'Succeeded') {
        Write-Output "Migration execution $execution succeeded. Verify the database before updating the deployment baseline."
        return
    }
    if ($status -cin @('Failed', 'Stopped')) {
        throw "Migration execution $execution ended with status $status; inspect it before retrying."
    }
    Start-Sleep -Seconds 10
} while ([DateTime]::UtcNow -lt $deadline)

throw "Migration execution $execution did not complete in time (last status: $status); inspect it before retrying."
