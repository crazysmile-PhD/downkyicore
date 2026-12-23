. (Join-Path $PSScriptRoot 'release-package-catalog.ps1')

function Get-ReleaseAssetDigests {
    param([Parameter(Mandatory)][string]$AssetDirectory)

    $files = @(Get-ChildItem -LiteralPath $AssetDirectory -Force)
    if ($files.Count -eq 0) {
        throw 'No assembled release assets were found.'
    }

    foreach ($file in $files) {
        if ($file.PSIsContainer -or $file.LinkType -or $file.Length -le 0) {
            throw 'Release assets must be nonempty regular files.'
        }
        [pscustomobject]@{
            name = $file.Name
            size = $file.Length
            digest = 'sha256:' + (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
}

function Assert-ReleaseEvidence {
    param(
        [Parameter(Mandatory)]$Evidence,
        [Parameter(Mandatory)][string]$ExpectedTag
    )

    if ($Evidence.schemaVersion -ne 1 -or $ExpectedTag -cne $env:GITHUB_REF_NAME -or
        $Evidence.tag -cne $ExpectedTag -or $Evidence.repository -cne $env:GITHUB_REPOSITORY -or
        $Evidence.commit -cne $env:GITHUB_SHA -or $Evidence.runId -cne $env:GITHUB_RUN_ID -or
        $env:GITHUB_SHA -cnotmatch '\A[0-9a-f]{40}\z' -or $env:GITHUB_RUN_ID -cnotmatch '\A[1-9][0-9]*\z' -or
        [string]::IsNullOrWhiteSpace($env:GITHUB_REPOSITORY) -or !$ExpectedTag.StartsWith('v', [StringComparison]::Ordinal)) {
        throw 'Release evidence does not match this repository, run, tag and commit.'
    }

    $version = $ExpectedTag.Substring(1)
    & (Join-Path $PSScriptRoot 'resolve-release-version.ps1') -Version $version | Out-Null
    $expected = @((Get-ReleasePackageCatalog -ExpectedVersion $version).Name) + (Get-VerificationArchiveName $version)
    $remaining = [Collections.Generic.HashSet[string]]::new([string[]]$expected, [StringComparer]::Ordinal)
    foreach ($asset in $Evidence.assets) {
        if (-not $remaining.Remove($asset.name) -or $asset.size -isnot [long] -or $asset.size -le 0 -or
            $asset.digest -cnotmatch '\Asha256:[0-9a-f]{64}\z') {
            throw 'Invalid or unexpected release asset evidence.'
        }
    }
    if ($remaining.Count -ne 0) {
        throw 'Incomplete release asset evidence.'
    }
}

function Write-ReleaseEvidence {
    param(
        [Parameter(Mandatory)][string]$AssetDirectory,
        [Parameter(Mandatory)][string]$OutputPath
    )

    $evidence = [pscustomobject]@{
        schemaVersion = 1
        repository = $env:GITHUB_REPOSITORY
        runId = $env:GITHUB_RUN_ID
        tag = $env:GITHUB_REF_NAME
        commit = $env:GITHUB_SHA
        assets = @(Get-ReleaseAssetDigests -AssetDirectory $AssetDirectory)
    }
    Assert-ReleaseEvidence -Evidence $evidence -ExpectedTag $env:GITHUB_REF_NAME
    $evidence | ConvertTo-Json -Depth 4 | Out-File -LiteralPath $OutputPath -Encoding utf8NoBOM -NoClobber
    (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash
}
