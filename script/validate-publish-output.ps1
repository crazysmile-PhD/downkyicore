param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDirectory,

    [Parameter(Mandatory = $true)]
    [string]$RuntimeIdentifier,

    [Parameter(Mandatory = $true)]
    [string]$ExpectedVersion,

    [Parameter(Mandatory = $true)]
    [string]$OutputPath,

    [string]$ExpectedManifestPath
)

$ErrorActionPreference = "Stop"

function Resolve-RequiredFile {
    param(
        [string]$Label,
        [string[]]$Candidates
    )

    foreach ($candidate in $Candidates) {
        $path = Join-Path $PublishDirectory $candidate
        if ((Test-Path -LiteralPath $path -PathType Leaf) -and (Get-Item -LiteralPath $path).Length -gt 0) {
            return (Resolve-Path -LiteralPath $path).Path
        }
    }

    throw "$Label is missing or empty in publish output: $PublishDirectory"
}

function ConvertTo-ComparableManifestJson {
    param([string]$Path)

    $manifest = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    $files = @(
        $manifest.files |
            Sort-Object -Property path |
            ForEach-Object {
                [ordered]@{
                    path = [string]$_.path
                    bytes = [long]$_.bytes
                    sha256 = ([string]$_.sha256).ToLowerInvariant()
                }
            }
    )
    return ([ordered]@{
        schemaVersion = [int]$manifest.schemaVersion
        runtimeIdentifier = [string]$manifest.runtimeIdentifier
        applicationVersion = [string]$manifest.applicationVersion
        files = $files
    } | ConvertTo-Json -Depth 5 -Compress)
}

$PublishDirectory = (Resolve-Path -LiteralPath $PublishDirectory).Path
$userDataDirectoryNames = [Collections.Generic.HashSet[string]]::new(
    [StringComparer]::OrdinalIgnoreCase)
foreach ($directoryName in @('Aria', 'Logs', 'Storage', 'Config', 'Bilibili', 'Cache', 'Media')) {
    [void]$userDataDirectoryNames.Add($directoryName)
}
$packagedUserData = @(
    Get-ChildItem -LiteralPath $PublishDirectory -Recurse -Force |
        Where-Object {
            $relativePath = [IO.Path]::GetRelativePath($PublishDirectory, $_.FullName)
            $segments = $relativePath -split '[\\/]'
            @($segments | Where-Object { $userDataDirectoryNames.Contains($_) }).Count -ne 0
        } |
        ForEach-Object { [IO.Path]::GetRelativePath($PublishDirectory, $_.FullName).Replace('\', '/') }
)
if ($packagedUserData.Count -ne 0) {
    throw "Published output contains user data paths: $($packagedUserData -join ', ')"
}

$downKyiAssembly = Resolve-RequiredFile "DownKyi assembly" @("DownKyi.dll")
$downKyiExecutable = Resolve-RequiredFile "DownKyi executable" @("DownKyi.exe", "DownKyi")
$ffmpegExecutable = Resolve-RequiredFile "FFmpeg executable" @("ffmpeg/ffmpeg.exe", "ffmpeg/ffmpeg")
$ffprobeExecutable = Resolve-RequiredFile "ffprobe executable" @("ffmpeg/ffprobe.exe", "ffmpeg/ffprobe")
$depsFile = Resolve-RequiredFile "DownKyi dependency manifest" @("DownKyi.deps.json")
$fluentTheme = Resolve-RequiredFile "Avalonia Fluent theme assembly" @("Avalonia.Themes.Fluent.dll")

$simpleTheme = Join-Path $PublishDirectory "Avalonia.Themes.Simple.dll"
if (Test-Path -LiteralPath $simpleTheme -PathType Leaf) {
    throw "Published output still contains Avalonia.Themes.Simple.dll."
}

$actualVersion = [Reflection.AssemblyName]::GetAssemblyName($downKyiAssembly).Version
$versionInfo = & (Join-Path $PSScriptRoot 'resolve-release-version.ps1') -Version $ExpectedVersion
$expected = [Version]$versionInfo.CoreVersion
if ($actualVersion.Major -ne $expected.Major -or
    $actualVersion.Minor -ne $expected.Minor -or
    $actualVersion.Build -ne $expected.Build) {
    throw "Published assembly version $actualVersion does not match expected version $ExpectedVersion."
}
$informationalVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($downKyiAssembly).ProductVersion
if (($informationalVersion -split '\+', 2)[0] -cne $ExpectedVersion) {
    throw "Published informational version $informationalVersion does not match expected version $ExpectedVersion."
}

$deps = Get-Content -LiteralPath $depsFile -Raw
if (-not $deps.Contains("Avalonia.Themes.Fluent", [StringComparison]::Ordinal)) {
    throw "Published dependency manifest does not contain Avalonia.Themes.Fluent."
}
if ($deps.Contains("Avalonia.Themes.Simple", [StringComparison]::Ordinal)) {
    throw "Published dependency manifest still contains Avalonia.Themes.Simple."
}

$manifestFiles = @(
    Get-ChildItem -LiteralPath $PublishDirectory -Recurse -Force -File |
        ForEach-Object {
            $item = $_
            [ordered]@{
                path = [IO.Path]::GetRelativePath($PublishDirectory, $item.FullName).Replace('\', '/')
                bytes = $item.Length
                sha256 = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        } |
        Sort-Object -Property path
)

$manifest = [ordered]@{
    schemaVersion = 1
    runtimeIdentifier = $RuntimeIdentifier
    applicationVersion = $ExpectedVersion
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString("O", [Globalization.CultureInfo]::InvariantCulture)
    files = $manifestFiles
}

$outputDirectory = Split-Path -Parent $OutputPath
if ($outputDirectory) {
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $OutputPath -Encoding utf8NoBOM

if (-not [string]::IsNullOrWhiteSpace($ExpectedManifestPath)) {
    $expectedManifest = ConvertTo-ComparableManifestJson -Path $ExpectedManifestPath
    $actualManifest = ConvertTo-ComparableManifestJson -Path $OutputPath
    if ($expectedManifest -cne $actualManifest) {
        throw 'Published output does not match the expected publish manifest.'
    }
}

Write-Output "Validated publish output for $RuntimeIdentifier and wrote $OutputPath"
