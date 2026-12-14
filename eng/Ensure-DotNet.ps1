[CmdletBinding()]
param([string] $GlobalJsonPath)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$globalJsonPath = if ($GlobalJsonPath) { $GlobalJsonPath } else { Join-Path $repoRoot 'global.json' }
$globalJson = Get-Content -Raw $globalJsonPath | ConvertFrom-Json
$sdkVersion = $globalJson.sdk.version
$installDirectory = Join-Path $repoRoot '.dotnet'
$dotnetExecutable = Join-Path $installDirectory 'dotnet.exe'
$sdkDirectory = Join-Path $installDirectory "sdk\\$sdkVersion"

# tar.exe refuses to extract beneath a symbolic link ("Cannot extract through
# symlink"), and SDKs newer than 10 ship as .tar.gz. Users who moved
# %LOCALAPPDATA%\ClypDat to another drive with a symlink hit that, so the
# installer gets the folder's real path.
function Resolve-PhysicalPath([string] $Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $current = [IO.Path]::GetPathRoot($full)
    foreach ($part in $full.Substring($current.Length).Split([char[]]@('\', '/'), [StringSplitOptions]::RemoveEmptyEntries)) {
        $current = Join-Path $current $part
        for ($depth = 0; $depth -lt 32; $depth++) {
            $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
            if (-not $item -or -not $item.LinkType) { break }
            $target = @($item.Target)[0]
            if (-not $target) { break }
            $target = $target -replace '^\\\\\?\\(?=[A-Za-z]:)', ''
            if ($target.StartsWith('\\?\')) { break }
            if (-not [IO.Path]::IsPathRooted($target)) { $target = Join-Path (Split-Path -Parent $current) $target }
            $current = [IO.Path]::GetFullPath($target)
        }
    }
    $current
}

if (-not (Test-Path -LiteralPath $dotnetExecutable) -or -not (Test-Path -LiteralPath $sdkDirectory)) {
    Write-Host "Installing .NET SDK $sdkVersion into $installDirectory"
    New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
    $physicalInstallDirectory = Resolve-PhysicalPath $installDirectory

    # Random per-run filename, not a predictable one: this script is downloaded and then
    # executed with -ExecutionPolicy Bypass, so a fixed path in a shared TEMP (the norm
    # on a build agent, where TEMP can be C:\Windows\Temp) is a file another local
    # account can pre-create or replace between the download and the run.
    $installerPath = Join-Path ([IO.Path]::GetTempPath()) ("clypdat-dotnet-install-" + [Guid]::NewGuid().ToString('N') + ".ps1")
    try {
        Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installerPath

        # Microsoft signs dotnet-install.ps1. Refusing an unsigned or tampered copy is
        # the difference between trusting TLS alone and trusting the publisher.
        $signature = Get-AuthenticodeSignature -LiteralPath $installerPath
        if ($signature.Status -ne 'Valid') {
            throw "dotnet-install.ps1 signature is $($signature.Status); refusing to run it."
        }
        $signerSubject = $signature.SignerCertificate.Subject
        if ($signerSubject -notmatch 'O=Microsoft Corporation') {
            throw "dotnet-install.ps1 is signed by an unexpected publisher: $signerSubject"
        }
        & "$env:SystemRoot\\System32\\WindowsPowerShell\\v1.0\\powershell.exe" `
            -NoProfile -ExecutionPolicy Bypass -File $installerPath `
            -Version $sdkVersion -InstallDir $physicalInstallDirectory -Architecture x64 -NoPath | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw ".NET SDK installation failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Remove-Item -LiteralPath $installerPath -Force -ErrorAction SilentlyContinue
    }
}

if (-not (Test-Path -LiteralPath $dotnetExecutable) -or -not (Test-Path -LiteralPath $sdkDirectory)) {
    throw "Repo-local .NET SDK $sdkVersion was not installed successfully."
}

Write-Output $dotnetExecutable
