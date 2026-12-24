param(
    [Parameter(Mandatory)][string]$Image,
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$Revision,
    [Parameter(Mandatory)][string]$Ref
)

$ErrorActionPreference = 'Stop'
if ($Repository -cnotmatch '^[A-Za-z0-9-]+/[A-Za-z0-9_.-]+$' -or
    $Revision -cnotmatch '^[a-f0-9]{40}$' -or $Ref -cne 'refs/heads/main') {
    throw 'The repository, current main revision, and ref are required.'
}
$owner = $Repository.Split('/')[0].ToLowerInvariant()
$pattern = '^ghcr\.io/' + [regex]::Escape($owner) + '/identity-migrate@sha256:[a-f0-9]{64}$'
if ($Image -cnotmatch $pattern) {
    throw 'The immutable Identity migration image must belong to this repository owner.'
}

& gh attestation verify "oci://$Image" --repo $Repository `
    --cert-identity "https://github.com/$Repository/.github/workflows/ci.yml@refs/heads/main" `
    --source-digest $Revision --source-ref $Ref --deny-self-hosted-runners
if ($LASTEXITCODE -ne 0) {
    throw 'Migration image provenance verification failed.'
}
