[CmdletBinding()]
param(
    [ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+\z')]
    [string] $Version,
    [ValidatePattern('^$|^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string] $UpdateRepository = '',
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (!$PSBoundParameters.ContainsKey('Version')) {
    $Version = & (Join-Path $PSScriptRoot 'get-project-version.ps1')
}
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $projectRoot 'artifacts/portable'
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$toolchain = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$toolchain) { throw 'Install Visual Studio Build Tools with Desktop development with C++.' }
$vcvars = Join-Path $toolchain 'VC/Auxiliary/Build/vcvars64.bat'

$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath
$stagingName = 'ronet-portable-' + [Guid]::NewGuid().ToString('N')
$staging = Join-Path $tempRoot $stagingName
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    $payload = Join-Path $staging 'payload'
    dotnet publish (Join-Path $projectRoot 'desktop/ronet111.csproj') -c Release -r win-x64 --self-contained true `
        --artifacts-path (Join-Path $staging 'dotnet') -o $payload `
        "-p:Version=$Version" "-p:UpdateRepository=$UpdateRepository" -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'Could not publish the single-file application.' }
    $files = @(Get-ChildItem -LiteralPath $payload -Recurse -File)
    if ($files.Count -ne 1 -or $files[0].Name -ne 'ronet111.exe') {
        throw 'Portable application has files outside the bundle.'
    }

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'portable.cpp') -Destination $staging
    Copy-Item -LiteralPath (Join-Path $projectRoot 'desktop/Assets/app.ico') -Destination (Join-Path $staging 'app.ico')
    Copy-Item -LiteralPath (Join-Path $projectRoot 'desktop/Assets/Fonts/unbounded_medium.ttf') -Destination $staging
    Copy-Item -LiteralPath (Join-Path $projectRoot 'desktop/Assets/Fonts/inter_regular.ttf') -Destination $staging
    # VERSIONINFO: имя и версия в свойствах файла, запросе UAC и диспетчере задач.
    $commaVersion = ($Version -replace '\.', ',') + ',0'
    Set-Content -LiteralPath (Join-Path $staging 'payload.rc') -Encoding ascii -Value @(
        '#include <winres.h>',
        '1 ICON "app.ico"',
        '101 RCDATA "payload\\ronet111.exe"',
        '102 RCDATA "unbounded_medium.ttf"',
        '103 RCDATA "inter_regular.ttf"',
        '104 DIALOGEX 0, 0, 300, 150',
        'STYLE WS_POPUP | WS_CAPTION | DS_MODALFRAME | DS_SETFONT | DS_CENTER | DS_SETFOREGROUND',
        'CAPTION "SV FIXER PC"',
        'FONT 9, "Segoe UI"',
        'BEGIN',
        '  CONTROL "", 1002, "Static", SS_ICON, 12, 12, 20, 20',
        '  LTEXT "", 1001, 42, 12, 246, 110, SS_NOPREFIX',
        '  DEFPUSHBUTTON "", IDYES, 178, 128, 52, 14',
        '  PUSHBUTTON "", IDNO, 236, 128, 52, 14',
        'END',
        '1 VERSIONINFO',
        "FILEVERSION $commaVersion",
        "PRODUCTVERSION $commaVersion",
        'FILEOS 0x40004',
        'FILETYPE 0x1',
        'BEGIN',
        '  BLOCK "StringFileInfo"',
        '  BEGIN',
        '    BLOCK "040904b0"',
        '    BEGIN',
        '      VALUE "CompanyName", "SV FIXER PC"',
        '      VALUE "FileDescription", "SV FIXER PC"',
        "      VALUE `"FileVersion`", `"$Version`"",
        '      VALUE "InternalName", "SV-FIXER-PC"',
        '      VALUE "OriginalFilename", "SV-FIXER-PC.exe"',
        '      VALUE "ProductName", "SV FIXER PC"',
        "      VALUE `"ProductVersion`", `"$Version`"",
        '    END',
        '  END',
        '  BLOCK "VarFileInfo"',
        '  BEGIN',
        '    VALUE "Translation", 0x409, 1200',
        '  END',
        'END')
    @"
@echo off
cd /d "%~dp0"
call "$vcvars" >nul
if errorlevel 1 exit /b 1
rc /nologo /fo payload.res payload.rc
if errorlevel 1 exit /b 1
cl /nologo /utf-8 /std:c++17 /O2 /EHsc /MT /W4 /WX portable.cpp payload.res /link /SUBSYSTEM:WINDOWS /DEPENDENTLOADFLAG:0x800 /OUT:SV-FIXER-PC.exe advapi32.lib gdi32.lib ole32.lib shell32.lib user32.lib
"@ | Set-Content -LiteralPath (Join-Path $staging 'build-launcher.cmd') -Encoding ascii

    Push-Location -LiteralPath $staging
    try {
        & cmd.exe /d /c (Join-Path $staging 'build-launcher.cmd')
        if ($LASTEXITCODE -ne 0) { throw 'Could not build the native launcher.' }
    }
    finally { Pop-Location }

    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $destination = Join-Path (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath 'SV-FIXER-PC.exe'
    Copy-Item -LiteralPath (Join-Path $staging 'SV-FIXER-PC.exe') -Destination $destination
    Get-FileHash -LiteralPath $destination -Algorithm SHA256
}
finally {
    $resolved = (Resolve-Path -LiteralPath $staging).ProviderPath
    if ((Split-Path -Parent $resolved) -eq $tempRoot -and (Split-Path -Leaf $resolved) -eq $stagingName) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
