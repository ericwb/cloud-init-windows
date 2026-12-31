<#
.SYNOPSIS
  Installs cloud-init for Windows into a template image.
.DESCRIPTION
  Run from an elevated PowerShell prompt, in the folder that holds cloud-init.exe.
  Copies the executable to Program Files, adds it to the machine PATH and registers
  the "cloud-init" service, which runs once on every boot.
.PARAMETER InstallDir
  Where to put cloud-init.exe.
.PARAMETER InstallOpenSsh
  Also install and start the OpenSSH Server Windows capability.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "$env:ProgramFiles\cloud-init",
    [switch]$InstallOpenSsh
)
$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell prompt.'
}

$source = Join-Path $PSScriptRoot 'cloud-init.exe'
if (-not (Test-Path $source)) { throw "cloud-init.exe not found next to this script ($PSScriptRoot)." }

if (Get-Service -Name 'cloud-init' -ErrorAction SilentlyContinue) {
    & (Join-Path $InstallDir 'cloud-init.exe') service uninstall | Out-Null
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item $source (Join-Path $InstallDir 'cloud-init.exe') -Force

$machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
if (($machinePath -split ';') -notcontains $InstallDir) {
    [Environment]::SetEnvironmentVariable('Path', "$machinePath;$InstallDir", 'Machine')
}

if ($InstallOpenSsh) {
    $cap = Get-WindowsCapability -Online -Name 'OpenSSH.Server*' | Select-Object -First 1
    if ($cap.State -ne 'Installed') { Add-WindowsCapability -Online -Name $cap.Name | Out-Null }
    Set-Service -Name sshd -StartupType Automatic
}

& (Join-Path $InstallDir 'cloud-init.exe') service install
if ($LASTEXITCODE -ne 0) { throw "cloud-init service install failed with exit code $LASTEXITCODE." }

Write-Host ''
Write-Host 'cloud-init is installed. Before turning this machine into a template:'
Write-Host '  1. cloud-init clean --logs'
Write-Host '  2. sysprep /generalize /oobe /shutdown /unattend:<path to Unattend.xml>'
