$ErrorActionPreference = 'Stop'
$script:deployScript = Join-Path $PSScriptRoot 'deploy-dev-app.ps1'
$image = 'ghcr.io/example/identity-api@sha256:' + ('a' * 64)

function global:az {
    $global:LASTEXITCODE = 0
    $command = $args[0..1] -join ' '
    if ($command -eq 'containerapp show') {
        $global:deployMock.showCount++
        $current = if ($global:deployMock.updated -or $global:deployMock.sameImage) { $global:deployMock.image } else { 'old' }
        $upstreams = if ($null -ne $global:deployMock.upstream) { @(@{ value = $global:deployMock.upstream; secretRef = $null }) } else { @() }
        return @{
            mode = $global:deployMock.mode
            provisioning = if ($global:deployMock.failProvisioning -and $global:deployMock.updated) { 'Failed' } else { 'Succeeded' }
            containers = @(@{ name = $global:deployMock.containerName; image = $current; upstreams = $upstreams })
            latest = 'api--latest'
            ready = 'api--latest'
        } | ConvertTo-Json -Depth 10 -Compress
    }
    if ($command -eq 'containerapp update') {
        if ($args -notcontains '--no-wait') { throw 'Update must be scoped and asynchronous.' }
        if ($global:deployMock.failUpdate) { $global:LASTEXITCODE = 1; return }
        $index = [Array]::IndexOf($args, '--set-env-vars')
        if ($index -ge 0) {
            if ($args[$index + 1] -cnotmatch '^API_UPSTREAM=') { throw 'Only API_UPSTREAM may be updated.' }
            if (!$global:deployMock.ignoreUpstreamUpdate) {
                $global:deployMock.upstream = $args[$index + 1].Substring('API_UPSTREAM='.Length)
            }
        }
        $global:deployMock.updated = $true
        return
    }
    if ($command -eq 'containerapp revision' -and $args[2] -eq 'show') {
        return @{ active = $true; health = 'Healthy'; traffic = 100 } | ConvertTo-Json -Compress
    }
    throw "Unexpected Azure CLI command: $command"
}

function Reset-Mock {
    $global:deployMock = @{ image = $image; mode = 'Single'; containerName = 'api'; updated = $false; sameImage = $false; failProvisioning = $false; failUpdate = $false; ignoreUpstreamUpdate = $false; upstream = $null; showCount = 0 }
}

try {
    Reset-Mock
    & $script:deployScript -ResourceGroup test -AppName test-api -ContainerName api -Image $image
    if (!$global:deployMock.updated) { throw 'The new image was not deployed.' }

    Reset-Mock
    $global:deployMock.sameImage = $true
    & $script:deployScript -ResourceGroup test -AppName test-api -ContainerName api -Image $image
    if ($global:deployMock.updated) { throw 'An existing image was unnecessarily redeployed.' }

    Reset-Mock
    $global:deployMock.sameImage = $true
    $global:deployMock.containerName = 'test-api'
    & $script:deployScript -ResourceGroup test -AppName test-api -ContainerName api -Image $image

    $webImage = 'ghcr.io/example/identity-web@sha256:' + ('b' * 64)
    Reset-Mock
    $global:deployMock.image = $webImage
    $global:deployMock.containerName = 'web'
    $global:deployMock.sameImage = $true
    $global:deployMock.upstream = 'old-api:8443'
    & $script:deployScript -ResourceGroup test -AppName test-web -ContainerName web -Image $webImage -ApiUpstream 'new-api:8443'
    if (!$global:deployMock.updated -or $global:deployMock.upstream -cne 'new-api:8443') {
        throw 'A changed web upstream was not deployed with an unchanged image.'
    }

    Reset-Mock
    $global:deployMock.image = $webImage
    $global:deployMock.containerName = 'web'
    $global:deployMock.sameImage = $true
    $global:deployMock.upstream = 'new-api:8443'
    & $script:deployScript -ResourceGroup test -AppName test-web -ContainerName web -Image $webImage -ApiUpstream 'new-api:8443'
    if ($global:deployMock.updated) { throw 'An existing upstream was unnecessarily redeployed.' }

    Reset-Mock
    $global:deployMock.image = $webImage
    $global:deployMock.containerName = 'web'
    $global:deployMock.sameImage = $true
    $global:deployMock.upstream = 'old-api:8443'
    $global:deployMock.failUpdate = $true
    $failed = $false
    try {
        & $script:deployScript -ResourceGroup test -AppName test-web -ContainerName web -Image $webImage -ApiUpstream 'new-api:8443'
    }
    catch {
        $failed = $_.Exception.Message -eq 'Azure CLI failed: az containerapp update'
    }
    if (!$failed) { throw 'An upstream update failure was not surfaced.' }

    Reset-Mock
    $global:deployMock.image = $webImage
    $global:deployMock.containerName = 'web'
    $global:deployMock.sameImage = $true
    $global:deployMock.upstream = 'old-api:8443'
    $global:deployMock.ignoreUpstreamUpdate = $true
    function Start-Sleep { throw 'Waiting for the requested upstream' }
    $waiting = $false
    try {
        & $script:deployScript -ResourceGroup test -AppName test-web -ContainerName web -Image $webImage -ApiUpstream 'new-api:8443'
    }
    catch {
        $waiting = $_.Exception.Message -eq 'Waiting for the requested upstream'
    }
    finally {
        Remove-Item Function:\Start-Sleep
    }
    if (!$waiting) { throw 'Deployment succeeded without verifying the requested upstream.' }

    foreach ($invalid in @('', 'bad/host', 'api:0', 'api:65536', 'api;return 200')) {
        Reset-Mock
        $global:deployMock.image = $webImage
        $global:deployMock.containerName = 'web'
        $failed = $false
        try {
            & $script:deployScript -ResourceGroup test -AppName test-web -ContainerName web -Image $webImage -ApiUpstream $invalid
        }
        catch {
            $failed = $true
        }
        if (!$failed -or $global:deployMock.showCount -ne 0) { throw 'An invalid upstream was not rejected before contacting Azure.' }
    }

    Reset-Mock
    $failed = $false
    try {
        & $script:deployScript -ResourceGroup test -AppName test-api -ContainerName api -Image $image -ApiUpstream 'new-api:8443'
    }
    catch {
        $failed = $true
    }
    if (!$failed -or $global:deployMock.showCount -ne 0) { throw 'API_UPSTREAM must only be configured on the web app.' }

    foreach ($case in @('image', 'mode', 'container', 'provisioning')) {
        Reset-Mock
        $candidate = $image
        if ($case -eq 'image') { $candidate = 'ghcr.io/example/identity-api:latest' }
        if ($case -eq 'mode') { $global:deployMock.mode = 'Multiple' }
        if ($case -eq 'container') { $global:deployMock.containerName = 'unrelated' }
        if ($case -eq 'provisioning') { $global:deployMock.failProvisioning = $true }
        $failed = $false
        try {
            & $script:deployScript -ResourceGroup test -AppName test-api -ContainerName api -Image $candidate
        }
        catch {
            $failed = $true
        }
        if (!$failed) { throw "The $case failure was not rejected." }
        if ($case -ne 'provisioning' -and $global:deployMock.updated) { throw "The $case failure changed the app." }
    }
    Write-Output 'Development application deployment safeguards passed.'
}
finally {
    Remove-Item Function:\az
    Remove-Variable deployMock -Scope Global
}
