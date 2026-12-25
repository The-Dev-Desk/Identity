$ErrorActionPreference = 'Stop'
$workflow = Get-Content -Raw (Join-Path $PSScriptRoot '..\.github\workflows\ci.yml')
$publicationJob = [regex]::Match($workflow, '(?ms)^  publish-dev-apps:\r?\n(?<body>.*?)(?=^  [a-zA-Z0-9_-]+:|\z)')
$deploymentJob = [regex]::Match($workflow, '(?ms)^  deploy-dev-worker:\r?\n(?<body>.*?)(?=^  [a-zA-Z0-9_-]+:|\z)')
if (!$publicationJob.Success -or $publicationJob.Groups['body'].Value -notmatch '(?m)^    environment: development-image-publish\r?$' -or
    !$deploymentJob.Success -or $deploymentJob.Groups['body'].Value -notmatch '(?m)^    environment: development-worker\r?$') {
    throw 'Image publication and deployment must use separate protected environments.'
}
$match = [regex]::Match($workflow, '(?ms)^      - name: Publish release images\r?\n.*?^        run: \|\r?\n(?<body>(?:^          [^\r\n]*(?:\r?\n|$))+)')
if (!$match.Success) { throw 'Application publish step was not found.' }
$publishScript = [regex]::Replace($match.Groups['body'].Value, '(?m)^ {10}', '')
$mock = @'
docker() {
  case "$1" in
    login) cat >/dev/null ;;
    tag) ;;
    push) printf '%s\n' "$MOCK_PUSH_OUTPUT"; return "$MOCK_PUSH_STATUS" ;;
    *) echo "Unexpected docker command: $*" >&2; return 1 ;;
  esac
}
'@

$env:GH_TOKEN = 'test-token'
$env:GITHUB_ACTOR = 'test-actor'
$env:GITHUB_REPOSITORY_OWNER = 'Example-Org'
$env:GITHUB_SHA = '1' * 40
$outputPath = [System.IO.Path]::GetTempFileName()
$env:GITHUB_OUTPUT = $outputPath.Replace('\', '/')
$digest = 'sha256:' + ('a' * 64)
$line = "$($env:GITHUB_SHA): digest: $digest size: 856"

function Invoke-Publish([string]$PushOutput, [int]$PushStatus = 0) {
    $env:MOCK_PUSH_OUTPUT = $PushOutput
    $env:MOCK_PUSH_STATUS = "$PushStatus"
    [System.IO.File]::WriteAllText($outputPath, '')
    $output = @(& bash -c ($mock + "`n" + $publishScript) 2>&1)
    return @{ Output = (($output -join "`n") + "`n" + [System.IO.File]::ReadAllText($outputPath)); ExitCode = $LASTEXITCODE }
}

try {
    $result = Invoke-Publish "layer: Pushed`n$line"
    foreach ($pair in @(@('api', 'api'), @('web', 'web'), @('migration', 'migrate'))) {
        $expected = "$($pair[0])=ghcr.io/example-org/identity-$($pair[1])@$digest"
        if ($result.ExitCode -ne 0 -or $result.Output -notmatch ('(?m)^' + [regex]::Escape($expected) + '\r?$')) {
            throw "Valid registry digest was not emitted: $($result.Output)"
        }
        foreach ($attestationOutput in @(
            "$($pair[0])_image=ghcr.io/example-org/identity-$($pair[1])",
            "$($pair[0])_digest=$digest"
        )) {
            if ($result.Output -notmatch ('(?m)^' + [regex]::Escape($attestationOutput) + '\r?$')) {
                throw "Attestation subject was not emitted: $attestationOutput"
            }
        }
    }

    foreach ($invalid in @('', "$($env:GITHUB_SHA): digest: sha256:bad size: 856", "$('2' * 40): digest: $digest size: 856", "$line`n$line")) {
        $result = Invoke-Publish $invalid
        if ($result.ExitCode -eq 0) { throw 'Invalid or ambiguous push output was accepted.' }
    }
    if ((Invoke-Publish $line 1).ExitCode -eq 0) { throw 'A failed image push was accepted.' }
}
finally {
    Remove-Item -LiteralPath $outputPath
}

$global:LASTEXITCODE = 0
Write-Output 'Application publish digest checks passed.'
