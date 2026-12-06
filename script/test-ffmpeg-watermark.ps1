[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$ToolDirectory
)

$ErrorActionPreference = 'Stop'
$directory = [IO.Path]::GetFullPath($ToolDirectory)
$extension = if ($IsWindows) { '.exe' } else { '' }
$ffmpeg = Join-Path $directory "ffmpeg$extension"
$ffprobe = Join-Path $directory "ffprobe$extension"
$versions = @()
$python = if ($IsWindows) { 'python' } else { 'python3' }
$sourceVersion = & $python "$PSScriptRoot/ffmpeg-source/build.py" --source-version
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($sourceVersion)) {
    throw 'Unable to determine the project FFmpeg source version.'
}
foreach ($tool in @($ffmpeg, $ffprobe)) {
    if (-not (Test-Path -LiteralPath $tool -PathType Leaf)) { throw "Missing FFmpeg tool: $tool" }
    $versionOutput = & $tool -version
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg tool could not start: $tool" }
    $versionOutput | Write-Output
    if ($versionOutput[0] -notmatch '^ff(?:mpeg|probe) version (\S+)') { throw "Unrecognized FFmpeg version: $tool" }
    $versions += $Matches[1]
}
if ($versions[0] -ne $versions[1]) { throw 'FFmpeg and FFprobe versions differ.' }
if (($versions[0] -split '-', 2)[0] -ne $sourceVersion.Trim()) {
    throw "FFmpeg version does not match the project source version $sourceVersion."
}
$filters = & $ffmpeg -hide_banner -filters
if ($LASTEXITCODE -ne 0) { throw 'Unable to inspect FFmpeg filters.' }
foreach ($filter in @('delogo', 'removelogo')) {
    if (-not ($filters -match "^\s*\S+\s+$filter\s")) { throw "Missing FFmpeg filter: $filter" }
}

$env:PATH = "$directory$([IO.Path]::PathSeparator)$env:PATH"
$env:DOWNKYI_EXPECT_FFMPEG_DIRECTORY = $directory
$env:DOWNKYI_PROJECT_FFMPEG_VERSION = $sourceVersion.Trim()
$env:DOWNKYI_REQUIRE_FFMPEG_TESTS = '1'
& "$PSScriptRoot/test-project.ps1" `
    -ProjectPath "$PSScriptRoot/../tests/DownKyi.Infrastructure.Tests/DownKyi.Infrastructure.Tests.csproj" `
    -Configuration Release `
    -ClassName @('DownKyi.Infrastructure.Tests.FfmpegDelogoRuntimeTests', 'DownKyi.Infrastructure.Tests.FfmpegFrameTimestampTests', 'DownKyi.Infrastructure.Tests.FfmpegRuntimeCompatibilityTests', 'DownKyi.Infrastructure.Tests.FfmpegSeekabilityIntegrationTests', 'DownKyi.Infrastructure.Tests.FfmpegProgressTests', 'DownKyi.Infrastructure.Tests.FfmpegHardwareEncoderDetectorTests')
if ($LASTEXITCODE -ne 0) { throw 'FFmpeg watermark runtime tests failed.' }
