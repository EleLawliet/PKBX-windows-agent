#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Removes the PKBX station agent service and its program files.

.DESCRIPTION
    Keeps %ProgramData%\PKBX\agent (credential, seq counter, buffered reports) unless -Purge is given:
    reinstalling then resumes with the same pairing. With -Purge the station must be paired again,
    and staff should revoke the old device in PKBX.
#>
param(
    [switch] $Purge,
    [string] $ServiceName = "PkbxAgent"
)

$ErrorActionPreference = "Stop"

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    if ($service.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force
        $service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
    }
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe could not delete $ServiceName" }
    Write-Host "Service $ServiceName removed"
}

$programDir = Join-Path $env:ProgramFiles "PKBX\Agent"
if (Test-Path $programDir) {
    Remove-Item -Recurse -Force $programDir
    Write-Host "Removed $programDir"
}

if ($Purge) {
    $dataDir = Join-Path $env:ProgramData "PKBX\agent"
    if (Test-Path $dataDir) {
        Remove-Item -Recurse -Force $dataDir
        Write-Host "Removed $dataDir (this station must be paired again)"
    }
}
