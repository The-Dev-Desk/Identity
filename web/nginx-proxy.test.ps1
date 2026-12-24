param(
    [string] $Image = "identity-proxy-verification:local"
)

$ErrorActionPreference = 'Stop'
$templateFile = [System.IO.Path]::GetTempFileName()
$envFile = [System.IO.Path]::GetTempFileName()
$container = $null
$server = $null
$network = $null
$certificateDirectory = $null

try {
    $template = (Get-Content -Raw (Join-Path $PSScriptRoot 'nginx.conf.template')).Replace(
        'proxy_pass https://', 'proxy_pass http://')
    $backend = @'

server {
    listen 8081;
    default_type text/plain;
    location / {
        return 200 "$http_x_forwarded_for|$remote_addr|$http_x_forwarded_proto";
    }
}

server {
    listen 8082;
    default_type text/plain;
    location = /v1/webhooks/stripe {
        return 200 "$request_method|$request_uri|$http_stripe_signature";
    }
    location / {
        return 200 "$request_uri|$http_authorization|$http_x_forwarded_for|$http_x_forwarded_proto|$http_host";
    }
}
'@
    Set-Content -LiteralPath $templateFile -Value ($template + $backend) -NoNewline
    Set-Content -LiteralPath $envFile -Value 'API_FORWARDED_FOR_HEADER=""'
    if (!$IsWindows) {
        [System.IO.File]::SetUnixFileMode($templateFile, (
            [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite -bor
            [System.IO.UnixFileMode]::GroupRead -bor [System.IO.UnixFileMode]::OtherRead))
    }

    foreach ($mode in @('standard', 'container-apps')) {
        $arguments = @(
            'run', '--detach',
            '--publish', '127.0.0.1::8080',
            '--mount', "type=bind,source=$templateFile,target=/etc/nginx/templates/default.conf.template,readonly",
            '--env', 'API_UPSTREAM=127.0.0.1:8081',
            '--env', 'BILLING_API_UPSTREAM=must-not-resolve.invalid'
        )
        if ($mode -eq 'container-apps') {
            $arguments += @('--env-file', $envFile)
        }
        $container = docker @arguments $Image
        if ($LASTEXITCODE -ne 0 -or -not $container) {
            throw "Could not start the $mode proxy test container."
        }

        try {
            $binding = docker port $container '8080/tcp'
            if ($LASTEXITCODE -ne 0 -or $binding -notmatch ':(\d+)$') {
                docker logs $container
                throw "Could not find the $mode proxy test port."
            }
            $base = "http://127.0.0.1:$($Matches[1])"
            $uri = "$base/v1/probe"
            $response = $null
            $lastError = $null
            for ($attempt = 0; $attempt -lt 20; $attempt++) {
                try {
                    $response = Invoke-WebRequest -Uri $uri -NoProxy -TimeoutSec 2 -Headers @{
                        'X-Forwarded-For' = '192.0.2.123'
                        'X-Forwarded-Proto' = 'http'
                    }
                    break
                } catch {
                    $lastError = $_
                    Start-Sleep -Milliseconds 500
                }
            }
            if (-not $response) {
                docker logs $container
                throw "The $mode proxy did not become ready: $lastError"
            }
            $parts = $response.Content -split '\|'
            if ($parts.Length -ne 3 -or $parts[2] -ne 'https') {
                throw "The $mode proxy returned unexpected forwarded headers."
            }
            if ($mode -eq 'standard') {
                [System.Net.IPAddress] $forwardedAddress = $null
                if (![System.Net.IPAddress]::TryParse($parts[0], [ref] $forwardedAddress) -or
                    $forwardedAddress.Equals([System.Net.IPAddress]::Parse('192.0.2.123'))) {
                    throw 'The standard proxy did not replace the supplied forwarded address with one IP address.'
                }
            }
            if ($mode -eq 'container-apps' -and $parts[0] -ne '') {
                throw 'The Container Apps proxy did not omit the forwarded address.'
            }
            $disabled = Invoke-WebRequest -Uri "$base/billing-api/v1/probe" `
                -NoProxy -TimeoutSec 2 -SkipHttpErrorCheck
            if ($disabled.StatusCode -ne 404) {
                throw 'The Billing proxy must be disabled by default.'
            }
            Write-Output "$mode proxy behavior verified."
        } finally {
            docker rm --force $container | Out-Null
            if ($LASTEXITCODE -ne 0) {
                throw "Could not remove the $mode proxy test container."
            }
            $container = $null
        }
    }

    foreach ($mode in @('standard', 'container-apps')) {
        $arguments = @(
            'run', '--detach',
            '--publish', '127.0.0.1::8080',
            '--add-host', 'billing.test:127.0.0.1',
            '--mount', "type=bind,source=$templateFile,target=/etc/nginx/templates/default.conf.template,readonly",
            '--env', 'API_UPSTREAM=127.0.0.1:8081',
            '--env', 'BILLING_PROXY_ENABLED=true',
            '--env', 'BILLING_API_UPSTREAM=billing.test:8082'
        )
        if ($mode -eq 'container-apps') {
            $arguments += @('--env-file', $envFile)
        }
        $container = docker @arguments $Image
        if ($LASTEXITCODE -ne 0 -or -not $container) {
            throw "Could not start the $mode Billing proxy test container."
        }
        try {
            $binding = docker port $container '8080/tcp'
            if ($LASTEXITCODE -ne 0 -or $binding -notmatch ':(\d+)$') {
                docker logs $container
                throw "Could not find the $mode Billing proxy test port."
            }
            $base = "http://127.0.0.1:$($Matches[1])"
            $response = $null
            for ($attempt = 0; $attempt -lt 20; $attempt++) {
                try {
                    $response = Invoke-WebRequest -Uri "$base/billing-api/v1/probe?value=1" `
                        -NoProxy -TimeoutSec 2 -Headers @{
                            Authorization = 'Bearer test-token'
                            Host = 'attacker.example'
                            'X-Forwarded-For' = '192.0.2.123'
                            'X-Forwarded-Proto' = 'http'
                        }
                    break
                } catch {
                    Start-Sleep -Milliseconds 500
                }
            }
            if (-not $response) {
                docker logs $container
                throw "The $mode Billing proxy did not become ready."
            }
            $parts = $response.Content -split '\|'
            if ($parts.Length -ne 5 -or $parts[0] -ne '/v1/probe?value=1' -or
                $parts[1] -ne 'Bearer test-token' -or $parts[3] -ne 'https' -or $parts[4] -ne 'billing.test:8082') {
                throw "The $mode Billing proxy did not preserve the path, query, authorization, or trusted upstream headers."
            }
            if ($mode -eq 'standard') {
                [System.Net.IPAddress] $forwardedAddress = $null
                if (![System.Net.IPAddress]::TryParse($parts[2], [ref] $forwardedAddress) -or
                    $forwardedAddress.Equals([System.Net.IPAddress]::Parse('192.0.2.123'))) {
                    throw 'The Billing proxy did not replace the supplied forwarded address.'
                }
            } elseif ($parts[2] -ne '') {
                throw 'The Container Apps Billing proxy did not omit the forwarded address.'
            }
            $root = Invoke-WebRequest -Uri "$base/billing-api/v1" -NoProxy -TimeoutSec 2
            if (($root.Content -split '\|')[0] -ne '/v1') {
                throw 'The Billing proxy did not rewrite the v1 root.'
            }
            $signature = 't=1700000000,v1=example'
            $webhook = Invoke-WebRequest -Uri "$base/billing-api/v1/webhooks/stripe?test=1" `
                -Method Post -ContentType 'application/json' -Body '{}' -NoProxy -TimeoutSec 2 `
                -Headers @{ 'Stripe-Signature' = $signature }
            if ($webhook.Content -cne "POST|/v1/webhooks/stripe?test=1|$signature") {
                throw 'The Billing proxy did not preserve the webhook method, rewritten path, or signature.'
            }
            foreach ($path in @('/billing-api', '/billing-api/v1evil', '/billing-api/v2/probe')) {
                $blocked = Invoke-WebRequest -Uri "$base$path" -NoProxy -TimeoutSec 2 -SkipHttpErrorCheck
                if ($blocked.StatusCode -ne 404) {
                    throw "The Billing proxy did not reject an unrelated path: $path"
                }
            }
            $identity = Invoke-WebRequest -Uri "$base/v1/probe" -NoProxy -TimeoutSec 2
            if (($identity.Content -split '\|').Length -ne 3) {
                throw 'Identity API requests were not isolated from Billing.'
            }
            Write-Output "$mode Billing proxy routing verified."
        } finally {
            docker rm --force $container | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Could not remove the $mode Billing proxy test container." }
            $container = $null
        }
    }

    foreach ($case in @(
        @{Name = 'missing upstream'; Env = @('BILLING_PROXY_ENABLED=true')},
        @{Name = 'invalid flag'; Env = @('BILLING_PROXY_ENABLED=yes')},
        @{Name = 'empty flag'; Env = @('BILLING_PROXY_ENABLED=')},
        @{Name = 'invalid hostname'; Env = @('BILLING_PROXY_ENABLED=true', 'BILLING_API_UPSTREAM=invalid/host')},
        @{Name = 'injected hostname'; Env = @('BILLING_PROXY_ENABLED=true', 'BILLING_API_UPSTREAM=billing.test;return 200')},
        @{Name = 'multiline hostname'; Env = @('BILLING_PROXY_ENABLED=true', "BILLING_API_UPSTREAM=billing.test`ninvalid")},
        @{Name = 'zero port'; Env = @('BILLING_PROXY_ENABLED=true', 'BILLING_API_UPSTREAM=billing.test:0')},
        @{Name = 'invalid port'; Env = @('BILLING_PROXY_ENABLED=true', 'BILLING_API_UPSTREAM=billing.test:65536')},
        @{Name = 'invalid CA path'; Env = @('BILLING_API_UPSTREAM_CA_FILE=invalid;path')}
    )) {
        $arguments = @('run', '--detach', '--env', 'API_UPSTREAM=127.0.0.1:8081')
        foreach ($value in $case.Env) { $arguments += @('--env', $value) }
        $container = docker @arguments $Image
        if ($LASTEXITCODE -ne 0 -or -not $container) { throw "Could not start the $($case.Name) test." }
        try {
            $state = $null
            for ($attempt = 0; $attempt -lt 20; $attempt++) {
                $state = docker inspect --format '{{.State.Running}} {{.State.ExitCode}}' $container
                if ($LASTEXITCODE -ne 0) { throw "Could not inspect the $($case.Name) test." }
                if ($state -match '^false [1-9]\d*$') { break }
                Start-Sleep -Milliseconds 250
            }
            if ($state -notmatch '^false [1-9]\d*$') {
                throw "The $($case.Name) configuration did not fail at startup."
            }
            Write-Output "$($case.Name) rejected."
        } finally {
            docker rm --force $container | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Could not remove the $($case.Name) test container." }
            $container = $null
        }
    }

    $certificateDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ("identity-proxy-" + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $certificateDirectory
    $key = [System.Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=api.test', $key, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $names = [System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $names.AddDnsName('api.test')
        $request.CertificateExtensions.Add($names.Build())
        $request.CertificateExtensions.Add(
            [System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $false, 0, $true))
        $usage = [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature -bor
            [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign
        $request.CertificateExtensions.Add(
            [System.Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new($usage, $true))
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddHours(1))
        try {
            [System.IO.File]::WriteAllText((Join-Path $certificateDirectory 'certificate.pem'), $certificate.ExportCertificatePem())
            [System.IO.File]::WriteAllText((Join-Path $certificateDirectory 'key.pem'), $key.ExportPkcs8PrivateKeyPem())
        } finally {
            $certificate.Dispose()
        }
    } finally {
        $key.Dispose()
    }

    if (!$IsWindows) {
        [System.IO.File]::SetUnixFileMode($certificateDirectory, [System.IO.UnixFileMode]::UserRead -bor
            [System.IO.UnixFileMode]::UserWrite -bor [System.IO.UnixFileMode]::UserExecute -bor
            [System.IO.UnixFileMode]::GroupRead -bor [System.IO.UnixFileMode]::GroupExecute -bor
            [System.IO.UnixFileMode]::OtherRead -bor [System.IO.UnixFileMode]::OtherExecute)
        foreach ($file in @('certificate.pem', 'key.pem')) {
            [System.IO.File]::SetUnixFileMode((Join-Path $certificateDirectory $file),
                [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite -bor
                [System.IO.UnixFileMode]::GroupRead -bor [System.IO.UnixFileMode]::OtherRead)
        }
    }

    $networkName = "identity-proxy-test-$([guid]::NewGuid().ToString('N'))"
    $network = docker network create $networkName
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the TLS test network.' }
    $serverScript = 'const fs=require("fs"),https=require("https");https.createServer({cert:fs.readFileSync("/certs/certificate.pem"),key:fs.readFileSync("/certs/key.pem")},(req,res)=>{res.setHeader("content-type","text/plain");res.end("verified-tls")}).listen(8443,"0.0.0.0");'
    $server = docker run --detach --network $networkName --network-alias api.test --network-alias wrong.test `
        --mount "type=bind,source=$certificateDirectory,target=/certs,readonly" `
        --entrypoint node node:24-alpine -e $serverScript
    if ($LASTEXITCODE -ne 0 -or -not $server) { throw 'Could not start the TLS test backend.' }

    foreach ($case in @(
        @{Name = 'trusted certificate'; Host = 'api.test'; IdentityCa = '/certs/certificate.pem'; BillingCa = '/certs/certificate.pem'; IdentityExpected = 200; BillingExpected = 200},
        @{Name = 'untrusted certificate'; Host = 'api.test'; IdentityCa = '/etc/ssl/certs/ca-certificates.crt'; BillingCa = '/etc/ssl/certs/ca-certificates.crt'; IdentityExpected = 502; BillingExpected = 502},
        @{Name = 'wrong hostname'; Host = 'wrong.test'; IdentityCa = '/certs/certificate.pem'; BillingCa = '/certs/certificate.pem'; IdentityExpected = 502; BillingExpected = 502},
        @{Name = 'Identity-only trusted certificate'; Host = 'api.test'; IdentityCa = '/certs/certificate.pem'; BillingCa = '/etc/ssl/certs/ca-certificates.crt'; IdentityExpected = 200; BillingExpected = 502},
        @{Name = 'Billing-only trusted certificate'; Host = 'api.test'; IdentityCa = '/etc/ssl/certs/ca-certificates.crt'; BillingCa = '/certs/certificate.pem'; IdentityExpected = 502; BillingExpected = 200}
    )) {
        $container = docker run --detach --network $networkName --publish '127.0.0.1::8080' `
            --mount "type=bind,source=$certificateDirectory,target=/certs,readonly" `
            --env "API_UPSTREAM=$($case.Host):8443" --env "API_UPSTREAM_CA_FILE=$($case.IdentityCa)" `
            --env 'BILLING_PROXY_ENABLED=true' --env "BILLING_API_UPSTREAM=$($case.Host):8443" `
            --env "BILLING_API_UPSTREAM_CA_FILE=$($case.BillingCa)" $Image
        if ($LASTEXITCODE -ne 0 -or -not $container) { throw "Could not start the $($case.Name) proxy." }
        try {
            $binding = docker port $container '8080/tcp'
            if ($LASTEXITCODE -ne 0 -or $binding -notmatch ':(\d+)$') { throw 'Could not find the TLS proxy port.' }
            $base = "http://127.0.0.1:$($Matches[1])"
            $uri = "$base/v1/probe"
            $response = $null
            for ($attempt = 0; $attempt -lt 20; $attempt++) {
                try {
                    $response = Invoke-WebRequest -Uri $uri -NoProxy -TimeoutSec 2 -SkipHttpErrorCheck
                    if ($case.IdentityExpected -ne 200 -or $response.StatusCode -eq 200) { break }
                } catch {
                    Start-Sleep -Milliseconds 500
                }
                Start-Sleep -Milliseconds 500
            }
            if (!$response -or $response.StatusCode -ne $case.IdentityExpected -or
                ($case.IdentityExpected -eq 200 -and $response.Content -ne 'verified-tls')) {
                docker logs $container
                docker logs $server
                throw "Unexpected result for $($case.Name): status $($response.StatusCode), body $($response.Content)."
            }
            $billingUri = "$base/billing-api/v1/probe"
            $billingResponse = Invoke-WebRequest -Uri $billingUri -NoProxy -TimeoutSec 2 -SkipHttpErrorCheck
            if ($billingResponse.StatusCode -ne $case.BillingExpected -or
                ($case.BillingExpected -eq 200 -and $billingResponse.Content -ne 'verified-tls')) {
                throw "Unexpected Billing TLS result for $($case.Name): status $($billingResponse.StatusCode)."
            }
            Write-Output "$($case.Name) TLS behavior verified."
        } finally {
            docker rm --force $container | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Could not remove the $($case.Name) proxy." }
            $container = $null
        }
    }
} finally {
    if ($container) {
        docker rm --force $container | Out-Null
    }
    if ($server) {
        docker rm --force $server | Out-Null
    }
    if ($network) {
        docker network rm $network | Out-Null
    }
    if ($certificateDirectory) {
        Remove-Item -LiteralPath (Join-Path $certificateDirectory 'certificate.pem'), (Join-Path $certificateDirectory 'key.pem') -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $certificateDirectory -Force
    }
    Remove-Item -LiteralPath $templateFile, $envFile -Force
}
