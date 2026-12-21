param([string]$Confirmation)

$ErrorActionPreference = 'Stop'

if ($Confirmation -cne 'APPLY') {
    throw 'Enter APPLY only after confirming a verified restorable backup.'
}
