$ErrorActionPreference = 'Stop'

$workflowPath = Join-Path $PSScriptRoot '..\.github\workflows\release-production.yml'
$ciPath = Join-Path $PSScriptRoot '..\.github\workflows\ci.yml'
$workflow = Get-Content -Raw $workflowPath
$workflowLines = Get-Content $workflowPath
$ci = Get-Content -Raw $ciPath
$terraformWorkloads = @(
    Get-Content -Raw (Join-Path $PSScriptRoot 'terraform\apps.tf')
    Get-Content -Raw (Join-Path $PSScriptRoot 'terraform\worker.tf')
    Get-Content -Raw (Join-Path $PSScriptRoot 'terraform\variables.tf')
    Get-Content -Raw (Join-Path $PSScriptRoot 'terraform\production.tfvars.example')
)
$readinessDoc = Get-Content -Raw (Join-Path $PSScriptRoot '..\docs\identity\production-readiness.md')

$productionBuild = [regex]::Match($workflow, '(?ms)^  build-production-web:\r?\n(?<body>.*?)(?=^  [a-zA-Z0-9_-]+:|\z)').Groups['body'].Value
$developmentBuild = [regex]::Match($ci, '(?ms)^  publish-dev-apps:\r?\n(?<body>.*?)(?=^  [a-zA-Z0-9_-]+:|\z)').Groups['body'].Value
if ($productionBuild -notmatch '--build-arg VITE_DEPLOYMENT_ENVIRONMENT=production' -or
    $productionBuild -notmatch '--build-arg VITE_BILLING_ENABLED=false' -or
    [regex]::Matches($productionBuild, '--build-arg VITE_DEPLOYMENT_ENVIRONMENT(?:=|\s)').Count -ne 1 -or
    [regex]::Matches($productionBuild, '--build-arg VITE_BILLING_ENABLED(?:=|\s)').Count -ne 1) {
    throw 'The production web image must explicitly disable development Billing.'
}
if ($developmentBuild -notmatch '--build-arg VITE_DEPLOYMENT_ENVIRONMENT=development' -or
    $developmentBuild -notmatch '--build-arg VITE_BILLING_ENABLED(?:\s|$)' -or
    -not $developmentBuild.Contains("VITE_BILLING_ENABLED: `${{ vars.VITE_BILLING_ENABLED || 'false' }}")) {
    throw 'The development image must explicitly select development and default Billing off.'
}

$workflowChecks = [ordered]@{
    'manual release entry point' = '(?m)^  workflow_dispatch:'
    'main-only release validation' = 'GITHUB_REF.*refs/heads/main'
    'migration approval environment' = '(?m)^\s+environment: production-migration\r?$'
    'deployment approval environment' = '(?m)^\s+environment: production-deployment\r?$'
    'production build approval environment' = '(?m)^\s+environment: production-build\r?$'
    'self-review protection check' = 'prevent_self_review -eq \$true'
    'protected-branch environment check' = 'deployment_branch_policy\.protected_branches'
    'private-network runner requirement' = 'identity-production-network'
    'web build before migration' = 'needs: \[validate-release, build-production-web\]'
    'migration before deployment' = 'needs: \[validate-release, build-production-web, migrate-production\]'
    'production web is scanned before publication' = '(?s)Scan production web image.*Publish scanned production web image'
    'deployment uses production web build output' = 'WEB_SOURCE_IMAGE: \$\{\{ needs\.build-production-web\.outputs\.image \}\}'
    'explicit migration confirmation' = 'CONFIRMATION.*APPLY'
    'immutable SHA-256 source refs' = 'sha256:\(\[a-f0-9\]\{64\}\)'
    'source revision metadata verification' = 'org\.opencontainers\.image\.revision'
    'production ACR identity validation' = 'Configured ACR name and login server'
    'same ACR for migration and deployment' = 'must target the same ACR'
    'digest-preserving promotion' = 'did not preserve the source'
    'successful CI run required' = 'successful main-branch CI run'
    'deployment uses image digests' = '\{0\}/\{1\}@\{2\}'
    'single-revision health verification' = 'activeRevisionsMode'
    'migration retry setting projection' = 'retries:properties\.configuration\.replicaRetryLimit'
    'worker preflight does not require ingress traffic' = '\$target\.Container -ne ''worker'' -and \$revision\.traffic -ne 100'
    'worker deployment does not require ingress traffic' = '\$target\.Container -eq ''worker'' -or \$revision\.traffic -eq 100'
    'no Terraform apply' = 'terraform apply'
}

foreach ($check in $workflowChecks.GetEnumerator()) {
    $options = [System.Text.RegularExpressions.RegexOptions]::IgnoreCase
    if ($check.Key -eq 'no Terraform apply') {
        if ([regex]::IsMatch($workflow, $check.Value, $options)) {
            throw 'The production release workflow must never run Terraform apply.'
        }
    }
    elseif (-not [regex]::IsMatch($workflow, $check.Value, $options)) {
        throw "Production release workflow is missing its $($check.Key) safeguard."
    }
}

foreach ($name in @('release_sha', 'api_image', 'worker_image', 'migration_image', 'confirmation')) {
    if (-not [regex]::IsMatch($workflow, "(?ms)^\s{6}${name}:\s*\r?\n\s{8}description:.*?\r?\n\s{8}required: true")) {
        throw "Production release must require the workflow_dispatch input: $name."
    }
}

foreach ($name in @(
    'AZURE_MIGRATION_CLIENT_ID', 'AZURE_DEPLOYMENT_CLIENT_ID',
    'AZURE_TENANT_ID', 'AZURE_SUBSCRIPTION_ID',
    'PRODUCTION_MIGRATION_RESOURCE_GROUP', 'PRODUCTION_APP_RESOURCE_GROUP',
    'PRODUCTION_ACR_NAME', 'PRODUCTION_ACR_LOGIN_SERVER',
    'PRODUCTION_MIGRATION_JOB_NAME', 'PRODUCTION_API_APP_NAME',
    'PRODUCTION_WEB_APP_NAME', 'PRODUCTION_WORKER_APP_NAME',
    'VITE_AUTH0_DOMAIN', 'VITE_AUTH0_CLIENT_ID', 'VITE_AUTH0_AUDIENCE',
    'VITE_MANAGED_VERIFICATION_ENABLED'
)) {
    if (-not $workflow.Contains($name)) {
        throw "Production release workflow must require the explicit environment value or secret: $name."
    }
}

foreach ($capture in @(
    '$sourceDigest = ''sha256:{0}'' -f $Matches[1]',
    '$sourceDigest = ''sha256:{0}'' -f $Matches[2]'
)) {
    if (-not $workflow.Contains($capture)) {
        throw 'Production image promotion must compare and publish full sha256-prefixed OCI digests.'
    }
}

$powershellBlocks = 0
for ($index = 0; $index -lt $workflowLines.Count; $index++) {
    if ($workflowLines[$index].Trim() -ne 'shell: pwsh') { continue }
    $runIndex = $index + 1
    while ($runIndex -lt $workflowLines.Count -and $workflowLines[$runIndex] -notmatch '^\s*run:\s*\|$') {
        $runIndex++
    }
    if ($runIndex -ge $workflowLines.Count) { throw 'A PowerShell workflow step has no literal run block.' }

    $runIndent = ([regex]::Match($workflowLines[$runIndex], '^\s*')).Length
    $bodyIndent = $runIndent + 2
    $scriptLines = [System.Collections.Generic.List[string]]::new()
    for ($bodyIndex = $runIndex + 1; $bodyIndex -lt $workflowLines.Count; $bodyIndex++) {
        $line = $workflowLines[$bodyIndex]
        if (-not [string]::IsNullOrWhiteSpace($line) -and ([regex]::Match($line, '^\s*')).Length -lt $bodyIndent) { break }
        $scriptLines.Add($(if ([string]::IsNullOrWhiteSpace($line)) { '' } else { $line.Substring($bodyIndent) }))
    }

    $tokens = $null
    $parseErrors = $null
    [System.Management.Automation.Language.Parser]::ParseInput(($scriptLines -join "`n"), [ref]$tokens, [ref]$parseErrors) | Out-Null
    if ($parseErrors.Count -gt 0) {
        throw "PowerShell workflow step has a syntax error: $($parseErrors[0].Message)"
    }
    $powershellBlocks++
    $index = $runIndex
}

if ($powershellBlocks -lt 6) { throw 'Expected all production Azure steps to use syntax-checked PowerShell blocks.' }

if ([regex]::Matches($ci, 'org\.opencontainers\.image\.revision=\$GITHUB_SHA').Count -lt 4) {
    throw 'CI must label API, web, worker, and migration release images with their source commit.'
}

if (($terraformWorkloads -join "`n") -match 'DeletionRecovery__Generation|deletion_recovery_generation' -or
    $readinessDoc -match 'DeletionRecovery:Generation|deletion_recovery_generation') {
    throw 'The deletion recovery generation must come from the external evidence journal, not an app setting.'
}

Write-Output 'Production release workflow safeguards are present.'
