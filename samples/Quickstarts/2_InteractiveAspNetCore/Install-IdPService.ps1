<#
.SYNOPSIS
    Install the OSCAR local IdentityServer as a Windows service (no Docker),
    using the portable Servy CLI.

.DESCRIPTION
    Reads two zips from the dropzone, extracts Servy, publishes (or reuses) the
    self-contained IdP, and installs it as an automatic Windows service that
    listens on http://+:5555. The IdP is self-contained (win-x64), so no .NET
    runtime is needed on the target. The signing key is pinned to the app
    directory via Servy's --startupDir so it persists across restarts.

.PARAMETER Uninstall
    Remove the service instead of installing it.

.EXAMPLE
    .\Install-IdPService.ps1            # install + start + verify
.EXAMPLE
    .\Install-IdPService.ps1 -Uninstall # remove the service
#>
[CmdletBinding()]
param([switch]$Uninstall)

$ErrorActionPreference = 'Stop'

# ---- Configuration ---------------------------------------------------------
$ServiceName = 'idp'
$DisplayName = 'OSCAR IdentityServer'
$Description = 'OSCAR local OIDC identity server (runs without Docker).'
$DevtoolsRoot = 'C:\Devtools'
$AppDir       = 'C:\Devtools\idp'
$ServyDir     = Join-Path $DevtoolsRoot 'servy'
$ServyExe     = Join-Path $ServyDir 'servy-10.8-net48-x64-portable\servy-cli.exe'
$DropZone     = '\\S10001\grpreg$\dropzone\Younes\idp'
$ServyZip    = Join-Path $DropZone 'servy-10.8-net48-x64-portable.zip'

function Write-Step { param($m) Write-Host ("`n==> {0}" -f $m) -ForegroundColor Cyan }

# ---- Admin check -----------------------------------------------------------
$isAdmin = ([Security.Principal.WindowsPrincipal] `
    [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "Re-launching elevated (accept the UAC prompt with your admin account)..." -ForegroundColor Yellow
    $relaunchArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    if ($Uninstall) { $relaunchArgs += '-Uninstall' }
    Start-Process powershell -Verb RunAs -ArgumentList $relaunchArgs
    exit
}

# ---- Uninstall path --------------------------------------------------------
if ($Uninstall) {
    Write-Step "Removing service '$ServiceName'..."
    if (Test-Path $ServyExe) { & $ServyExe remove -n $ServiceName -q }
    else { sc.exe delete $ServiceName }
    Write-Host "Done." -ForegroundColor Green
    exit 0
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
function Expand-Zip($zip, $dest) {
    if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
    New-Item -ItemType Directory -Force $dest | Out-Null
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entries = $archive.Entries
        $i = 0
        foreach ($entry in $entries) {
            $i++
            $target = [System.IO.Path]::GetFullPath((Join-Path $dest $entry.FullName))
            # Zip-slip guard (ExtractToDirectory does this for us; keep it in the manual loop).
            if (-not $target.StartsWith($dest, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Illegal path in zip: $($entry.FullName)"
            }
            if ($entry.FullName.EndsWith('/')) {
                New-Item -ItemType Directory -Force $target | Out-Null
            } else {
                New-Item -ItemType Directory -Force (Split-Path $target -Parent) | Out-Null
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
            }
            Write-Progress -Activity "Extracting $(Split-Path $zip -Leaf)" `
                -Status "$i / $($entries.Count)" `
                -PercentComplete (($i / $entries.Count) * 100)
        }
    } finally {
        $archive.Dispose()
        Write-Progress -Activity "Extracting $(Split-Path $zip -Leaf)" -Completed
    }
}

# ---- Servy -----------------------------------------------------------------
if (-not (Test-Path $ServyExe)) {
    if (-not (Test-Path $ServyZip)) {
        Write-Error "Servy zip not found at $ServyZip. Place servy-10.8-net48-x64-portable.zip in $DropZone."
        exit 1
    }
    Write-Step "Extracting Servy..."
    Expand-Zip $ServyZip $ServyDir
    if (-not (Test-Path $ServyExe)) { Write-Error "servy-cli.exe not found at $ServyExe after extraction."; exit 1 }
}
Write-Host "    Servy: $ServyExe"

# ---- Locate the IdP zip and place it at C:\Devtools\idp --------------------
$idpZip = Get-ChildItem -Path $DropZone -Filter '*.zip' |
    Where-Object { $_.FullName -ne $ServyZip } | Select-Object -First 1
if (-not $idpZip) {
    Write-Error "No IdP zip found in $DropZone (other than the Servy zip)."
    exit 1
}
Write-Host "    IdP zip: $($idpZip.FullName)"

# Stage the zip locally: extracting from the UNC share is slow/flaky.
$localZip = Join-Path $DevtoolsRoot $idpZip.Name
$staged = Get-Item $localZip -ErrorAction SilentlyContinue
if (-not $staged -or $staged.Length -ne $idpZip.Length -or
    $staged.LastWriteTime -ne $idpZip.LastWriteTime) {
    Write-Host "    Copying to $localZip (missing or changed)..."
    Copy-Item $idpZip.FullName $localZip
} else {
    Write-Host "    Reusing $localZip (unchanged)"
}

Write-Step "Placing the IdP at $AppDir..."
$runningSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($runningSvc -and $runningSvc.Status -eq 'Running') {
    Write-Host "    Stopping running service '$ServiceName'..."
    Stop-Service -Name $ServiceName -Force
}
$Holder = Join-Path $DevtoolsRoot ('idp-extract-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
Expand-Zip $localZip $Holder          # zip is rooted at 'idp/' -> $Holder\idp\...

$keyBackup = $null
if (Test-Path $AppDir) {
    if (Test-Path "$AppDir\tempkey.jwk") {
        $keyBackup = Join-Path $Holder 'tempkey.jwk'
        Copy-Item "$AppDir\tempkey.jwk" $keyBackup
    }
    # Preserve operator config + database across reinstalls.
    if (Test-Path "$AppDir\idp.ini") { Copy-Item "$AppDir\idp.ini" $DevtoolsRoot -Force }
    if (Test-Path "$AppDir\idp.db*") {
        if (Test-Path (Join-Path $DevtoolsRoot 'idp.db*')) { Remove-Item (Join-Path $DevtoolsRoot 'idp.db*') -Force }
        Copy-Item "$AppDir\idp.db*" $DevtoolsRoot -Force
    }
    try {
        Remove-Item -Recurse -Force $AppDir
    } catch {
        Write-Error "Cannot remove $AppDir - it is in use. Close any console window whose current directory is $AppDir (or run 'cd \' in it), make sure the '$ServiceName' service is stopped, then re-run."
        exit 1
    }
}
Move-Item "$Holder\idp" $AppDir
if ($keyBackup) { Copy-Item $keyBackup "$AppDir\tempkey.jwk" }
if (Test-Path (Join-Path $DevtoolsRoot 'idp.ini')) { Move-Item (Join-Path $DevtoolsRoot 'idp.ini') $AppDir -Force }
if (Test-Path (Join-Path $DevtoolsRoot 'idp.db*')) { Move-Item (Join-Path $DevtoolsRoot 'idp.db*') $AppDir -Force }
Remove-Item $Holder -Recurse -Force

# Publish from source, or reuse already-published output.
$csproj = Get-ChildItem -Path $AppDir -Filter 'IdentityServer.csproj' -Recurse | Select-Object -First 1
if ($csproj) {
    Write-Step "Publishing $($csproj.FullName)..."
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Error "dotnet SDK not on PATH. Publish locally and zip the output instead, or install the .NET 11 SDK."
        exit 1
    }
    dotnet publish $csproj.FullName -c Release -r win-x64 --self-contained true -o $AppDir
}
if (-not (Test-Path (Join-Path $AppDir 'IdentityServer.exe'))) {
    Write-Error "IdentityServer.exe missing in $AppDir. Zip the self-contained published output (see RUN-AS-WINDOW-SERVICE.md)."
    exit 1
}

# ---- Install service -------------------------------------------------------
Write-Step "Installing service '$ServiceName'..."
$exePath = Join-Path $AppDir 'IdentityServer.exe'
$startDir = $AppDir
$installArgs = @(
    'install', '-n', $ServiceName,
    '-p', $exePath,
    '--startupDir', "`"$startDir`"",
    '--startupType', 'Automatic',
    '--envVars', "ASPNETCORE_URLS=http://+:5555;ASPNETCORE_ENVIRONMENT=Development",
    '--displayName', $DisplayName,
    '--description', $Description,
    '-q'
)
& $ServyExe @installArgs
if ($LASTEXITCODE -ne 0) {
    Write-Error "Servy install failed (exit $LASTEXITCODE)."
    exit 1
}

# ---- Start + verify --------------------------------------------------------
Write-Step "Starting service '$ServiceName'..."
& $ServyExe start -n $ServiceName -q
Start-Sleep -Seconds 3
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc -or $svc.Status -ne 'Running') {
    Write-Error "Service is not Running (status: $($svc.Status)). Check the Windows Services console."
    exit 1
}

$url = 'http://localhost:5555/.well-known/openid-configuration'
try {
    $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 10
    Write-Host "    Discovery $url -> $($r.StatusCode)" -ForegroundColor Green
} catch {
    Write-Warning "Discovery endpoint did not respond: $_"
}

Write-Host "`nService '$ServiceName' installed and running." -ForegroundColor Green
Write-Host "  App dir     : $AppDir" -ForegroundColor Gray
Write-Host "  Signing key : $AppDir\tempkey.jwk (persists across restarts)" -ForegroundColor Gray
Write-Host "  Manage      : & '$ServyExe' start|stop|remove -n $ServiceName" -ForegroundColor Gray
Write-Host "  Uninstall   : .\Install-IdPService.ps1 -Uninstall" -ForegroundColor Gray

# SIG # Begin signature block
# MIIF0QYJKoZIhvcNAQcCoIIFwjCCBb4CAQExDzANBglghkgBZQMEAgEFADB5Bgor
# BgEEAYI3AgEEoGswaTA0BgorBgEEAYI3AgEeMCYCAwEAAAQQH8w7YFlLCE63JNLG
# KX7zUQIBAAIBAAIBAAIBAAIBADAxMA0GCWCGSAFlAwQCAQUABCCXjLE2drQUMySt
# NHO5xKk+GfZc7UbkNFB/YWl1JJ1ReqCCAzIwggMuMIICFqADAgECAhAhSLhs/t+s
# sE0ywLK2GzohMA0GCSqGSIb3DQEBCwUAMC8xLTArBgNVBAMMJFlvdW5lcyBFbCBr
# YXJhbWEgLSBPU0NBUiBJZFAgc2NyaXB0czAeFw0yNjExMjcxNDQ3NTVaFw0yNzEx
# MjcxNTA3NTVaMC8xLTArBgNVBAMMJFlvdW5lcyBFbCBrYXJhbWEgLSBPU0NBUiBJ
# ZFAgc2NyaXB0czCCASIwDQYJKoZIhvcNAQEBBQADggEPADCCAQoCggEBALmQ/x0h
# AjUtuGrG+8CKUuDvbKHooUrk9NNUmmN5KpP5VjECVrVpxkd2m9ZuTr/RUD5MXm1d
# Y8olaGMlfSyIYLtnQciQPD5TthbK8UyBf02+rTZqfZq3/KKhLB/YasxA5OVL6qIM
# KTrzem/L2sU0gDzq0FQE5p1IxMSMB9Wd23+QcJcmNxw0JB1DumMzsRVnxNGJnjON
# 9NUeYFRhhPdH0bi/HaD4bcFmPZUYov8GeAgXxfi9dTaBCaUX2z/vegXVxFyuzTvA
# Y8aLzXz5t2FPs/qITTHeABkCgCkQl4JvA9vxPFcuTgm0kcVxtMPuspF8EfIVekAt
# bPVtBOGJ0N4a8LkCAwEAAaNGMEQwDgYDVR0PAQH/BAQDAgeAMBMGA1UdJQQMMAoG
# CCsGAQUFBwMDMB0GA1UdDgQWBBQBBR2mTeoUich6XSG5cMn8pbbhVjANBgkqhkiG
# 9w0BAQsFAAOCAQEAtEexZHGPVKyrJat3LQfYfr5/cPkzoidMc+xX3SAV+2L0eqzj
# YHjW/v+Cy6OnuLqS/DPTF4aCXhoBg7+qtKd8GRW2Siylph3hFVw8zDo4xUih3ctW
# PxN4nCgwNkWS77GouHuPgXHkTd1V0b65UiMeh6pFsnvdysi8J5WaF39WgShEDMvS
# 3zzqIG6WkUxcGpOqUQLWfeAZ3WevrmUsHO3c0xakt3OoWMhV80onAOx7bbYcjbrr
# cdCeZfFVka7Rf1NdWO4NTK9KsiYu/rs31vKFZIfNKOFnQ2SuH1NvSG6PSJUG+2ad
# PDZftG6qYlPkCjLvlFERBeHUIQqhCi+rzctMszGCAfUwggHxAgEBMEMwLzEtMCsG
# A1UEAwwkWW91bmVzIEVsIGthcmFtYSAtIE9TQ0FSIElkUCBzY3JpcHRzAhAhSLhs
# /t+ssE0ywLK2GzohMA0GCWCGSAFlAwQCAQUAoIGEMBgGCisGAQQBgjcCAQwxCjAI
# oAKAAKECgAAwGQYJKoZIhvcNAQkDMQwGCisGAQQBgjcCAQQwHAYKKwYBBAGCNwIB
# CzEOMAwGCisGAQQBgjcCARUwLwYJKoZIhvcNAQkEMSIEILtPSr3oL2kLeDdtrMfS
# rZXrmebWm+SuNO3uR1kBhepCMA0GCSqGSIb3DQEBAQUABIIBAHgMDsmvLtRRBFvS
# S40TvJHvZx5myXrWPqOyX/HubEXbwMnJ/5fMdGlHH1FlLdEwYl2UP4AmINjt3vI7
# QwMn46R3qQ+1ukskIJBrIRTt+Aqh43Cms4EWRw9rBiYHWK/sFaT67ENPBb+mXeSo
# IOHtUcXLAeuCnU8EpM/gz+fH53CVzPWOsduwJM17DBrEFOM7khUavAmN4ariRP4P
# S6e7AronXlE8NBVbdn/U1W4Ypqv6KL5V7JuslkCIPSTgAHFe1n3hqqMasMRZ1ENT
# 9GkGXQAcnIYWOLrpDtzua7clCG88wl21yFvH5BqntvY9q509GE+YA0otFEGnPzYB
# JFD5wBc=
# SIG # End signature block
