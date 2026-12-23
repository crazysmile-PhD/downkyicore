[CmdletBinding()]
param(
    [Parameter(Mandatory, ParameterSetName = 'Local')]
    [string]$ReleaseJsonPath,

    [Parameter(Mandatory, ParameterSetName = 'Local')]
    [string]$AssetDirectory,

    [Parameter(Mandatory, ParameterSetName = 'Workflow')]
    [string]$EvidencePath,

    [Parameter(Mandatory, ParameterSetName = 'Workflow')]
    [ValidatePattern('\A[0-9a-fA-F]{64}\z')]
    [string]$EvidenceSha256,

    [Parameter(Mandatory)]
    [string]$ExpectedTag
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'release-asset-evidence.ps1')

if (-not $ExpectedTag.StartsWith('v', [StringComparison]::Ordinal)) {
    throw "Expected tag '$ExpectedTag' does not start with v."
}
$versionInfo = & (Join-Path $PSScriptRoot 'resolve-release-version.ps1') -Version $ExpectedTag.Substring(1)
if ($PSCmdlet.ParameterSetName -eq 'Workflow') {
    $bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $EvidencePath).Path)
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    if (-not [string]::Equals($hash, $EvidenceSha256, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Release evidence digest does not match the publishing job.'
    }
    $evidence = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    Assert-ReleaseEvidence -Evidence $evidence -ExpectedTag $ExpectedTag
    $expectedAssets = $evidence.assets
    $release = & (Join-Path $PSScriptRoot 'read-published-release.ps1') -ExpectedTag $ExpectedTag
}
else {
    $expectedAssets = @(Get-ReleaseAssetDigests -AssetDirectory $AssetDirectory)
    $release = Get-Content -LiteralPath $ReleaseJsonPath -Raw | ConvertFrom-Json
}

if (-not [string]::Equals($release.tag_name, $ExpectedTag, [StringComparison]::Ordinal)) {
    throw "Published release tag does not match expected tag '$ExpectedTag'."
}
if ($release.draft -isnot [bool] -or $release.draft) {
    throw 'Published release is still a draft or has no draft status.'
}
if ($release.prerelease -isnot [bool] -or $release.prerelease -ne $versionInfo.IsPrerelease) {
    throw 'Published release prerelease status does not match its version.'
}
if ($release.immutable -isnot [bool] -or -not $release.immutable) {
    throw 'Published release is not immutable.'
}

$remaining = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
foreach ($asset in $expectedAssets) {
    $remaining.Add($asset.name, $asset)
}
foreach ($remote in $release.assets) {
    if (-not $remaining.ContainsKey($remote.name)) {
        throw 'Unexpected or duplicate published release asset.'
    }
    $expected = $remaining[$remote.name]
    if ($remote.size -isnot [long] -or $remote.size -ne $expected.size) {
        throw "Published asset '$($expected.name)' size does not match the uploaded file."
    }
    if ($remote.digest -isnot [string] -or $remote.digest -cnotmatch '\Asha256:[a-fA-F0-9]{64}\z' -or
        -not [string]::Equals($remote.digest, $expected.digest, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Published asset '$($expected.name)' digest does not match the uploaded file."
    }
    $null = $remaining.Remove($remote.name)
}
if ($remaining.Count -ne 0) {
    throw 'Published release asset inventory is incomplete.'
}

Write-Output "Verified immutable published release $ExpectedTag with $($expectedAssets.Count) exact asset(s)."
