[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')]
    [string] $Runtime = 'win-x64',
    [ValidateSet('Both', 'Gui', 'Cli')]
    [string] $Component = 'Both',
    [string] $OutputDirectory,
    [string] $OfflineSource
)

# Publish complete folders. The WUA worker is a separate application and shares
# the host's runtime, so a single-file publish or copying just the EXE is unsafe.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $OutputDirectory = Join-Path $root "bin\portable\SmartUpdate-$Runtime-$stamp"
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ((Test-Path -LiteralPath $destination) -and
    (!(Test-Path -LiteralPath $destination -PathType Container) -or
     (Get-ChildItem -LiteralPath $destination -Force | Select-Object -First 1))) {
    throw "Choose an empty output folder to avoid mixing builds. The existing folder is unchanged: $destination"
}
$publishOptions = @(
    '-c', 'Release', '-r', $Runtime, '--self-contained', 'true', '-o', $destination,
    '-m:1', '-p:PublishSingleFile=false', '-p:PublishTrimmed=false',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-p:CopyOutputSymbolsToPublishDirectory=false'
)
if ($OfflineSource) {
    $feed = (Resolve-Path -LiteralPath $OfflineSource).ProviderPath
    if (!(Test-Path -LiteralPath $feed -PathType Container)) {
        throw "The offline package directory is missing: $feed"
    }
    $publishOptions += @('--source', $feed, '-p:NuGetAudit=false')
}
$projects = @()
if ($Component -ne 'Gui') { $projects += 'SmartUpdate.Cli' }
if ($Component -ne 'Cli') { $projects += 'SmartUpdate.Gui' }

Push-Location -LiteralPath $root
try {
    foreach ($project in $projects) {
        $projectFile = Join-Path $root "src\$project\$project.csproj"
        & dotnet publish $projectFile @publishOptions
        if ($LASTEXITCODE -ne 0) { throw "Failed to publish $project ($LASTEXITCODE)." }
    }
    $required = @('SmartUpdate.Engine.dll', 'System.Management.dll', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll')
    if ($projects -contains 'SmartUpdate.Gui') { $required += 'PresentationFramework.dll' }
    $runtimeVersion = $null
    foreach ($name in ($projects + 'SmartUpdate.WuaWorker')) {
        $required += @("$name.exe", "$name.dll", "$name.deps.json", "$name.runtimeconfig.json")
        $config = Get-Content -Raw -LiteralPath (Join-Path $destination "$name.runtimeconfig.json") | ConvertFrom-Json
        $frameworks = @($config.runtimeOptions.includedFrameworks)
        $net = @($frameworks | Where-Object { $_.name -eq 'Microsoft.NETCore.App' })
        if ($net.Count -ne 1 -or ($runtimeVersion -and $net[0].version -ne $runtimeVersion)) {
            throw "Missing or inconsistent self-contained runtime for $name."
        }
        $runtimeVersion = $net[0].version
        $manifest = Get-Content -Raw -LiteralPath (Join-Path $destination "$name.deps.json") | ConvertFrom-Json
        if (!$manifest.runtimeTarget.name.EndsWith("/$Runtime", [StringComparison]::OrdinalIgnoreCase)) {
            throw "The runtime in $name.deps.json does not match $Runtime."
        }
    }
    foreach ($file in $required) {
        if (!(Test-Path -LiteralPath (Join-Path $destination $file) -PathType Leaf)) {
            throw "An expected portable file is missing: $file"
        }
    }
    foreach ($notice in @('LICENSE', 'NOTICE', 'THIRD-PARTY-NOTICES.md')) {
        if (Test-Path -LiteralPath (Join-Path $root $notice) -PathType Leaf) {
            Copy-Item -LiteralPath (Join-Path $root $notice) -Destination (Join-Path $destination "SmartUpdate-$notice")
        }
    }
    Write-Host "Portable $Runtime package verified (.NET $runtimeVersion) in $destination"
    Write-Host 'Keep the complete folder together when distributing or extracting the application.'
}
finally {
    Pop-Location
}
