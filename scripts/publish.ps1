<#
.SYNOPSIS
    Builds the MOP Tracker website (ASP.NET Core API + Next.js frontend) into one folder,
    ready to upload to a Plesk (Windows/IIS) site.

.DESCRIPTION
    1. Builds the frontend as static files, calling the API at /backend on the same site.
    2. Publishes the .NET backend for win-x64, self-contained (the server does not need the
       .NET 10 runtime installed, only IIS with the ASP.NET Core Module).
    3. Copies the frontend into the backend's wwwroot folder.

    Run from the repository root:
        powershell -ExecutionPolicy Bypass -File scripts\publish.ps1

    Output: publish\  (upload its contents to the site's httpdocs folder).

.PARAMETER Output
    Output folder. Default: publish (in the repository root).

.PARAMETER FrameworkDependent
    Publish without the bundled .NET runtime (smaller; needs the .NET 10 Hosting Bundle on the server).
#>
param(
    [string]$Output = "publish",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$frontend = Join-Path $root "frontend"
$backend = Join-Path $root "backend"
$out = if ([IO.Path]::IsPathRooted($Output)) { $Output } else { Join-Path $root $Output }

function Invoke-Step([string]$Title, [scriptblock]$Action) {
    Write-Host ""
    Write-Host "==> $Title" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) { throw "$Title failed (exit code $LASTEXITCODE)." }
}

if (-not (Test-Path (Join-Path $backend "appsettings.Production.json"))) {
    throw "backend\appsettings.Production.json is missing. Copy backend\appsettings.Production.example.json to it and fill in the real values."
}

Push-Location $frontend
try {
    if (-not (Test-Path "node_modules")) { Invoke-Step "Installing frontend packages" { npm ci } }
    # Same-site API path; set here so it wins over frontend\.env.local (used for local development).
    $env:NEXT_PUBLIC_API_URL = "/backend"
    Invoke-Step "Building frontend (static export)" { npm run build }
}
finally {
    Remove-Item Env:NEXT_PUBLIC_API_URL -ErrorAction SilentlyContinue
    Pop-Location
}

if (Test-Path $out) {
    Write-Host ""
    Write-Host "==> Clearing $out" -ForegroundColor Cyan
    Remove-Item $out -Recurse -Force
}

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
Invoke-Step "Publishing backend (win-x64, self-contained=$selfContained)" {
    dotnet publish (Join-Path $backend "MopTracker.Api.csproj") -c Release -r win-x64 --self-contained $selfContained -o $out
}

Write-Host ""
Write-Host "==> Copying frontend into wwwroot" -ForegroundColor Cyan
$wwwroot = Join-Path $out "wwwroot"
New-Item -ItemType Directory -Force $wwwroot | Out-Null
Copy-Item (Join-Path $frontend "out\*") $wwwroot -Recurse -Force

# Avatars uploaded so far (first deployment only: never overwrite the server's uploads folder).
$avatars = Join-Path $backend "uploads\avatars"
New-Item -ItemType Directory -Force (Join-Path $out "uploads\avatars") | Out-Null
if (Test-Path $avatars) {
    Get-ChildItem $avatars -File | Where-Object { $_.Name -ne ".gitkeep" } | Copy-Item -Destination (Join-Path $out "uploads\avatars") -Force
}
New-Item -ItemType Directory -Force (Join-Path $out "logs") | Out-Null

Write-Host ""
Write-Host "Done: $out" -ForegroundColor Green
Write-Host "Upload the CONTENTS of this folder to the Plesk site's httpdocs folder (see README: 'Deploy on Plesk')."
Write-Host "On later deployments, do not delete the server's uploads\ folder (users' avatars live there)."
