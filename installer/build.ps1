[CmdletBinding()]
param(
    [ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+\z')]
    [string] $Version,
    [string] $OutputDirectory,
    [string] $WixPath
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (!$PSBoundParameters.ContainsKey('Version')) {
    $Version = & (Join-Path $PSScriptRoot 'get-project-version.ps1')
}
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $projectRoot 'artifacts/installers'
}

$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath
$stagingName = 'ronet-msi-' + [Guid]::NewGuid().ToString('N')
$staging = Join-Path $tempRoot $stagingName
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    if (!$WixPath) {
        $toolDirectory = Join-Path $staging 'tools'
        dotnet tool install wix --version 6.0.2 --tool-path $toolDirectory
        if ($LASTEXITCODE -ne 0) { throw 'Could not restore the WiX build tool.' }
        $WixPath = Join-Path $toolDirectory 'wix.exe'
    }

    $payload = Join-Path $staging 'payload'
    dotnet publish (Join-Path $projectRoot 'desktop/ronet111.csproj') -c Release -r win-x64 --self-contained true `
        --artifacts-path (Join-Path $staging 'dotnet') -o $payload `
        "-p:Version=$Version" -p:DebugType=None -p:DebugSymbols=false -warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'Could not publish the self-contained application.' }

    $name = "SV-FIXER-PC-$Version-win-x64.msi"
    $package = Join-Path $staging $name
    & $WixPath build (Join-Path $PSScriptRoot 'ronet111.wxs') -arch x64 `
        -bindpath "payload=$payload" -define "ProductVersion=$Version" -define "IconPath=$(Join-Path $projectRoot 'desktop/Assets/app.ico')" -out $package
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the MSI.' }

    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $destination = Join-Path (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath $name
    Copy-Item -LiteralPath $package -Destination $destination
    Get-FileHash -LiteralPath $destination -Algorithm SHA256
}
finally {
    $resolved = (Resolve-Path -LiteralPath $staging).ProviderPath
    if ((Split-Path -Parent $resolved) -eq $tempRoot -and (Split-Path -Leaf $resolved) -eq $stagingName) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
