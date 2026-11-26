$ErrorActionPreference = 'Stop'
$project = Join-Path (Split-Path -Parent $PSScriptRoot) 'desktop/ronet111.csproj'
$version = dotnet msbuild $project -nologo -getProperty:Version -p:Configuration=Release -p:RuntimeIdentifier=win-x64 |
    Select-Object -Last 1
if ($LASTEXITCODE -ne 0) { throw 'Could not evaluate the desktop project version.' }
if ($version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z') {
    throw 'The desktop project version must have three numeric components.'
}
$version
