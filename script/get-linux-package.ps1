[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Directory,

    [Parameter(Mandatory)]
    [string]$ExpectedName
)

$ErrorActionPreference = 'Stop'
$extension = [IO.Path]::GetExtension($ExpectedName)
$packages = @(Get-ChildItem -LiteralPath $Directory -File -Force | Where-Object Extension -EQ $extension)
if ($packages.Count -ne 1 -or -not [string]::Equals($packages[0].Name, $ExpectedName, [StringComparison]::Ordinal)) {
    throw "Expected exactly one $extension package named '$ExpectedName'."
}

$packages[0]
