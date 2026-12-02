#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs the PKBX station agent as a Windows service (PkbxAgent).

.DESCRIPTION
    Copies the published service to %ProgramFiles%\PKBX\Agent, creates %ProgramData%\PKBX\agent
    readable only by SYSTEM and Administrators (it holds the DPAPI-protected credential), registers
    the service to start automatically as LocalSystem and to restart on failure.
    Hardening Windows (kiosk account, Shell Launcher, policies) is done separately with Microsoft's tools.

.EXAMPLE
    .\install.ps1 -Source ..\publish\service -KioskAccount .\pkbx-kiosk
#>
param(
    [Parameter(Mandatory)] [string] $Source,
    [string] $BaseUrl = "https://pkbx.land",
    [string] $KioskAccount = "",
    [string] $ServiceName = "PkbxAgent"
)

$ErrorActionPreference = "Stop"

$programDir = Join-Path $env:ProgramFiles "PKBX\Agent"
$dataDir = Join-Path $env:ProgramData "PKBX\agent"
$exe = Join-Path $programDir "Pkbx.Agent.Service.exe"

if (-not (Test-Path (Join-Path $Source "Pkbx.Agent.Service.exe"))) {
    throw "Pkbx.Agent.Service.exe not found in $Source (run dotnet publish first)"
}
if ($BaseUrl -notmatch '^https://') { throw "BaseUrl must be https: $BaseUrl" }
if ($KioskAccount) {
    # fails early if the account does not exist
    $null = (New-Object System.Security.Principal.NTAccount($KioskAccount)).Translate([System.Security.Principal.SecurityIdentifier])
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Stopping the existing $ServiceName service"
    Stop-Service -Name $ServiceName -Force
    $existing.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
}

Write-Host "Copying the agent to $programDir"
New-Item -ItemType Directory -Force -Path $programDir | Out-Null
Copy-Item -Path (Join-Path $Source "*") -Destination $programDir -Recurse -Force

Write-Host "Creating $dataDir (SYSTEM and Administrators only)"
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
# well-known SIDs, so this works whatever the Windows language: S-1-5-18 SYSTEM, S-1-5-32-544 Administrators
& icacls.exe $dataDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls failed on $dataDir" }

# Values are quoted so an account name with spaces survives Windows' argument parsing.
$arguments = "`"--Pkbx:BaseUrl=$BaseUrl`""
if ($KioskAccount) { $arguments += " `"--Pkbx:KioskAccount=$KioskAccount`"" }
$binPath = "`"$exe`" $arguments"

# Not sc.exe for the path: Windows PowerShell 5.1 does not escape embedded quotes when calling a
# native exe, so "C:\Program Files\..." would reach sc.exe split at the space. New-Service and the
# registry take the string as is.
if ($existing) {
    Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName" -Name ImagePath -Value $binPath
    Set-Service -Name $ServiceName -StartupType Automatic
} else {
    New-Service -Name $ServiceName -BinaryPathName $binPath -DisplayName "PKBX Agent" -StartupType Automatic | Out-Null
}
$registered = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName").ImagePath
if ($registered -ne $binPath) { throw "Service path not registered as expected: $registered" }
& sc.exe description $ServiceName "PKBX station agent: locks and unlocks this PC for PKBX sessions." | Out-Null
# restart after 5 s, 5 s, then 30 s; the failure count resets after a day
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
& sc.exe failureflag $ServiceName 1 | Out-Null

Write-Host "Starting $ServiceName"
Start-Service -Name $ServiceName
Write-Host "Installed. The pairing code appears on the lock screen and in $dataDir\logs."
