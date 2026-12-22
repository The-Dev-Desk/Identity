param(
    [Parameter(Mandatory)]
    [string]$ResourceGroup,

    [Parameter(Mandatory)]
    [string]$AppName,

    [Parameter(Mandatory)]
    [ValidateSet('api', 'web')]
    [string]$ContainerName,

    [Parameter(Mandatory)]
    [string]$Image,

    [string]$ApiUpstream
)

$ErrorActionPreference = 'Stop'

function Invoke-AzureCli {
    param([string[]]$Arguments)

    $result = & az @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Azure CLI failed: az $($Arguments[0..1] -join ' ')"
    }

    return $result
}

if ($Image -cnotmatch "^ghcr\.io/[a-z0-9._-]+/identity-$ContainerName@sha256:[a-f0-9]{64}$") {
    throw "The $ContainerName image must be an immutable GHCR digest."
}

$updateUpstream = $PSBoundParameters.ContainsKey('ApiUpstream')
if ($updateUpstream) {
    if ($ContainerName -ne 'web' -or
        $ApiUpstream -cnotmatch '^(?<host>[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?)*)(?::(?<port>[0-9]{1,5}))?$' -or
        $Matches.host.Length -gt 253 -or @($Matches.host -split '\.' | Where-Object { $_.Length -gt 63 }).Count -gt 0 -or
        ($Matches.port -and ([int]$Matches.port -lt 1 -or [int]$Matches.port -gt 65535))) {
        throw 'API_UPSTREAM must be a valid hostname and optional port for the web app.'
    }
}

$appArguments = @('--resource-group', $ResourceGroup, '--name', $AppName)
$query = "{mode:properties.configuration.activeRevisionsMode,containers:properties.template.containers[].{name:name,image:image,upstreams:env[?name=='API_UPSTREAM'].{value:value,secretRef:secretRef}},latest:properties.latestRevisionName,ready:properties.latestReadyRevisionName,provisioning:properties.provisioningState}"
$app = Invoke-AzureCli -Arguments (@('containerapp', 'show') + $appArguments + @('--query', $query, '--output', 'json')) | ConvertFrom-Json

if ($app.mode -ne 'Single' -or $app.provisioning -ne 'Succeeded' -or @($app.containers).Count -ne 1 -or
    $app.containers[0].name -cnotin @($ContainerName, $AppName)) {
    throw "The development $ContainerName app must be a provisioned single-revision app with one matching container."
}

$upstreams = @($app.containers[0].upstreams | Where-Object { $null -ne $_ })
$upstreamMatches = !$updateUpstream -or (
    $upstreams.Count -eq 1 -and !$upstreams[0].secretRef -and $upstreams[0].value -ceq $ApiUpstream
)
if ($app.containers[0].image -cne $Image -or !$upstreamMatches) {
    $updateArguments = @('containerapp', 'update') + $appArguments + @('--image', $Image)
    if ($updateUpstream -and !$upstreamMatches) {
        $updateArguments += @('--set-env-vars', "API_UPSTREAM=$ApiUpstream")
    }
    Invoke-AzureCli -Arguments ($updateArguments + @('--no-wait', '--output', 'none')) | Out-Null
}

$deadline = [DateTime]::UtcNow.AddMinutes(10)
do {
    $deployed = Invoke-AzureCli -Arguments (@('containerapp', 'show') + $appArguments + @('--query', $query, '--output', 'json')) | ConvertFrom-Json
    if ($deployed.provisioning -in @('Failed', 'Canceled')) {
        throw "Azure reported $ContainerName provisioning state: $($deployed.provisioning)."
    }
    $deployedUpstreams = @($deployed.containers[0].upstreams | Where-Object { $null -ne $_ })
    $deployedUpstreamMatches = !$updateUpstream -or (
        $deployedUpstreams.Count -eq 1 -and !$deployedUpstreams[0].secretRef -and $deployedUpstreams[0].value -ceq $ApiUpstream
    )
    if ($deployed.containers[0].image -ceq $Image -and $deployedUpstreamMatches -and $deployed.provisioning -eq 'Succeeded' -and
        $deployed.latest -and $deployed.ready -ceq $deployed.latest) {
        $revision = Invoke-AzureCli -Arguments (@('containerapp', 'revision', 'show') + $appArguments + @(
            '--revision', $deployed.latest, '--query', '{active:properties.active,health:properties.healthState,traffic:properties.trafficWeight}', '--output', 'json'
        )) | ConvertFrom-Json
        if ($revision.active -and $revision.health -eq 'Healthy' -and $revision.traffic -eq 100) {
            Write-Output "The $ContainerName revision $($deployed.latest) is healthy and receiving all traffic."
            return
        }
    }
    Start-Sleep -Seconds 5
} while ([DateTime]::UtcNow -lt $deadline)

throw "Azure did not confirm the requested $ContainerName image, configuration, health, and traffic within 10 minutes."
