[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Path,

    [Parameter(Mandatory)]
    [string]$PackageName
)

$ErrorActionPreference = 'Stop'
$line = [IO.File]::ReadAllText((Get-Item -LiteralPath $Path).FullName)
$match = [Regex]::Match($line, '\A([a-fA-F0-9]{64})  ([^\r\n]+)(?:\r?\n)?\z')
if (-not $match.Success) {
    throw "Malformed SHA-256 sidecar: $([IO.Path]::GetFileName($Path))"
}
if (-not [string]::Equals($match.Groups[2].Value, $PackageName, [StringComparison]::Ordinal)) {
    throw "SHA-256 sidecar names the wrong package, expected $PackageName."
}

$match.Groups[1].Value
