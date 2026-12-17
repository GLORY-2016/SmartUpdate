[CmdletBinding()]
param(
    [string] $OutputDirectory,
    [string] $OfflineSource
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$gui = Join-Path $root 'src\SmartUpdate.Gui'
$project = Join-Path $gui 'SmartUpdate.Gui.csproj'
$version = ([xml](Get-Content -Raw -LiteralPath $project)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected an explicit application version.' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root "bin\release\$version" }
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$stem = "SmartUpdate-$version-win-x64.exe"
$exe = Join-Path $destination $stem
if (Test-Path -LiteralPath $exe) { throw "File already exists. Choose a fresh destination: $exe" }
$work = Join-Path $root ('bin\packaging\' + [guid]::NewGuid().ToString('N'))
$notices = Join-Path $work 'notices'
$bundle = Join-Path $work 'app'
foreach ($path in @($notices, $bundle, $destination)) { [void][IO.Directory]::CreateDirectory($path) }
$flags = @('-r','win-x64','-m:1','-p:SelfContained=true','-p:PublishSingleFile=true',
           '-p:IncludeAllContentForSelfExtract=true','-p:EnableCompressionInSingleFile=true',
           '-p:PublishTrimmed=false','-p:DebugSymbols=false','-p:DebugType=None',
           '-p:Configuration=Release')
$feed = @()
if ($OfflineSource) {
    $feed = @('--source',(Resolve-Path -LiteralPath $OfflineSource).ProviderPath,'-p:NuGetAudit=false')
}

Push-Location -LiteralPath $root
try {
    & dotnet restore $project @flags @feed
    if ($LASTEXITCODE) { throw 'Release restore failed.' }
    $assets = Get-Content -Raw -LiteralPath (Join-Path $gui 'obj\project.assets.json') | ConvertFrom-Json
    $packages = @($assets.packageFolders.PSObject.Properties.Name)
    $runtime = @($assets.project.frameworks.PSObject.Properties.Value.downloadDependencies)
    function Get-ReleasePackage([string]$name) {
        $dependency = $runtime | Where-Object { $_.name -eq $name } | Select-Object -First 1
        if ($dependency) { $packageVersion = $dependency.version.TrimStart('[').Split(',')[0] }
        else {
            $library = $assets.libraries.PSObject.Properties.Name | Where-Object { $_ -like "$name/*" } | Select-Object -First 1
            $packageVersion = $library.Split('/')[1]
        }
        foreach ($cache in $packages) {
            $path = Join-Path $cache "$name\$packageVersion"
            if (Test-Path -LiteralPath $path -PathType Container) { return $path }
        }
        throw "Missing notice from $name for $packageVersion."
    }
    function Copy-PackageNotice([string]$name, [string]$file, [string]$output) {
        $path = Join-Path (Get-ReleasePackage $name) $file
        Copy-Item -LiteralPath $path -Destination (Join-Path $notices $output)
    }
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $notices 'MIT.txt')
    Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination $notices
    Copy-PackageNotice 'Microsoft.NETCore.App.Runtime.win-x64' 'LICENSE.TXT' 'Runtime-License.txt'
    Copy-PackageNotice 'Microsoft.NETCore.App.Runtime.win-x64' 'THIRD-PARTY-NOTICES.TXT' 'Runtime-Notices.txt'
    Copy-PackageNotice 'Microsoft.WindowsDesktop.App.Runtime.win-x64' 'LICENSE' 'Desktop-License.txt'
    Copy-PackageNotice 'System.Management' 'THIRD-PARTY-NOTICES.TXT' 'Management-Notices.txt'
    # Both processes need self-contained hosts. The desktop host unpacks the
    # independently bundled WUA worker into its versioned extraction folder.
    $workerDir = Join-Path $work 'worker'
    $worker = Join-Path $workerDir 'SmartUpdate.WuaWorker.exe'
    & dotnet publish src/SmartUpdate.WuaWorker/SmartUpdate.WuaWorker.csproj @flags --no-restore -o $workerDir
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $worker) -or
        @(Get-ChildItem -LiteralPath $workerDir -File -Force -Recurse).Count -ne 1) {
        throw 'The Windows Update helper was not published as a standalone EXE.'
    }
    & dotnet publish $project @flags --no-restore -o $bundle "-p:SmartUpdateNotices=$notices" "-p:SmartUpdateStandaloneWorker=$worker"
    if ($LASTEXITCODE) { throw 'Release publish failed.' }
    $files = @(Get-ChildItem -LiteralPath $bundle -File -Recurse -Force)
    if ($files.Count -ne 1 -or $files[0].Name -ne 'SmartUpdate.Gui.exe') {
        throw 'The single-file build left loose dependencies.'
    }
    $isolated = Join-Path $bundle $stem
    Rename-Item -LiteralPath $files[0].FullName -NewName $stem
    $original = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
    try {
        $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $work 'extracted'
        $process = Start-Process -FilePath $isolated -WorkingDirectory $bundle -ArgumentList '--verify-package' -WindowStyle Hidden -PassThru
        if (!$process.WaitForExit(90000)) {
            $process.Kill()
            throw 'The isolated package test timed out.'
        }
        if ($process.ExitCode -ne 0) { throw "Isolated package test failed ($($process.ExitCode))." }
    }
    finally { $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $original }
    Copy-Item -LiteralPath $isolated -Destination $exe
    $hash = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($exe)
    try { $digest = [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
    finally { $stream.Dispose(); $hash.Dispose() }
    [IO.File]::WriteAllText("$exe.sha256", "$digest  $stem" + [Environment]::NewLine, [Text.Encoding]::ASCII)
    Write-Host "Verified single-file release $exe (SHA-256 $digest)"
}
finally { Pop-Location }
