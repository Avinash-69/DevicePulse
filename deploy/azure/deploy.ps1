<#
.SYNOPSIS
    Builds DevicePulse and deploys it to an Azure App Service as one app.

.DESCRIPTION
    The Angular build is copied into the API's wwwroot, so the API serves the site and itself
    from one origin (see Program.cs, "single-app hosting"). The app's configuration (connection
    string, signing key, Super Admin) lives in the App Service's application settings, never here.

    Requires the Azure CLI, signed in (az login), the .NET SDK and Node.

.EXAMPLE
    ./deploy/azure/deploy.ps1 -AppName devicepulse-sepmc
#>
param(
    [Parameter(Mandatory)] [string] $AppName,
    [string] $ResourceGroup = 'rg-devicepulse'
)

$ErrorActionPreference = 'Stop'

function Invoke-Step([string] $Name, [scriptblock] $Action) {
    Write-Host "==> $Name" -ForegroundColor Cyan

    # Native tools are judged by their exit code. Under 'Stop', Windows PowerShell 5.1 turns any
    # line a tool writes to stderr (az prints plain warnings there) into a terminating error.
    $ErrorActionPreference = 'Continue'
    & $Action 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE) { throw "$Name failed with exit code $LASTEXITCODE." }
}

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$web = Join-Path $root 'frontend\devicepulse-web'
$out = Join-Path ([IO.Path]::GetTempPath()) 'devicepulse-deploy'

if (Test-Path $out) { [IO.Directory]::Delete($out, $true) }
New-Item -ItemType Directory -Path $out | Out-Null

Push-Location $web
try {
    if (-not (Test-Path 'node_modules')) { Invoke-Step 'Install web dependencies' { npm ci } }
    Invoke-Step 'Build web app' { npm run build -- --configuration production }
}
finally { Pop-Location }

Invoke-Step 'Publish API' {
    dotnet publish (Join-Path $root 'backend\src\DevicePulse.Api\DevicePulse.Api.csproj') `
        -c Release -o (Join-Path $out 'app') /p:UseAppHost=false --nologo -v q
}

$wwwroot = Join-Path $out 'app\wwwroot'
New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
Copy-Item -Path (Join-Path $web 'dist\devicepulse-web\browser\*') -Destination $wwwroot -Recurse

# tar rather than Compress-Archive: Windows PowerShell 5.1 writes backslashes into zip entry
# names, which Linux App Service then extracts as file names containing backslashes.
$zip = Join-Path $out 'app.zip'
Invoke-Step 'Package' { tar.exe -a -cf $zip -C (Join-Path $out 'app') . }

Invoke-Step "Deploy to $AppName" {
    az webapp deploy -g $ResourceGroup -n $AppName --src-path $zip --type zip --restart true -o none
}

Write-Host "Deployed: https://$AppName.azurewebsites.net" -ForegroundColor Green
