[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$pattern = '^(?<core>(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*))(?:-beta\.(?<beta>[1-9]\d*))?$'
if ($Version -cnotmatch $pattern) {
    throw "Release version '$Version' must be a stable major.minor.patch version or a beta in major.minor.patch-beta.N form."
}

$core = $Matches.core
$beta = $Matches.beta
$isBeta = -not [string]::IsNullOrEmpty($beta)
[pscustomobject]@{
    Version = $Version
    CoreVersion = $core
    NativePackageVersion = if ($isBeta) { "$core~beta.$beta" } else { $core }
    IsPrerelease = $isBeta
    ReleaseName = if ($isBeta) { "v$core Beta $beta" } else { "v$core" }
}
