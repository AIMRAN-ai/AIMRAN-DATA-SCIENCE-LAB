param(
    [Parameter(Mandatory = $true)][string]$Url,
    [int]$TimeoutSeconds = 30
)
# G2 primitive: poll an engine health endpoint until it returns a 2xx, or fail
# loudly after TimeoutSeconds. Used against a NON-default port so a green result
# proves the port is truly wired (arg/env driven), not hardcoded.
. (Join-Path $PSScriptRoot 'common.ps1')

Write-Section "Engine health probe: $Url"
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$ok = $false
$lastError = ''
while ((Get-Date) -lt $deadline) {
    try {
        $resp = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 5
        if ($resp.StatusCode -ge 200 -and $resp.StatusCode -lt 300) {
            $ok = $true
            Write-Host "  2xx response: $($resp.StatusCode)"
            break
        }
        $lastError = "status $($resp.StatusCode)"
    }
    catch {
        $lastError = $_.Exception.Message
        Start-Sleep -Milliseconds 500
    }
}
if (-not $ok) {
    throw "Health probe FAILED: no 2xx from $Url within $TimeoutSeconds s (last: $lastError)"
}
Write-Host ''
Write-Host "Health probe PASSED: $Url"
