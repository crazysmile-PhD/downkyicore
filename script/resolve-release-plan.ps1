[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExpectedVersion,

    [ValidateSet('PackageCatalog', 'BuildPlan', 'ValidationMatrix')]
    [string]$View = 'PackageCatalog',

    [switch]$AsJson
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'release-package-catalog.ps1')

$result = switch ($View) {
    'PackageCatalog' {
        @(Get-ReleasePackageCatalog -ExpectedVersion $ExpectedVersion)
        break
    }
    'BuildPlan' {
        Get-ReleaseBuildPlan -ExpectedVersion $ExpectedVersion
        break
    }
    'ValidationMatrix' {
        (Get-ReleaseBuildPlan -ExpectedVersion $ExpectedVersion).matrices.validation
        break
    }
}

if ($AsJson) {
    $result | ConvertTo-Json -Depth 8 -Compress
}
else {
    $result
}
