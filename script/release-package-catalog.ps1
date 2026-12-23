function Get-ReleasePackageCatalog {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$ExpectedVersion
    )

    @(
        [pscustomobject]@{
            Scope = 'Windows'
            Name = "DownKyi-$ExpectedVersion-1.win-x64.zip"
            Kind = 'zip'
            RuntimeIdentifier = 'win-x64'
            Manifest = 'publish-manifest-win-x64.json'
            Transport = $null
        },
        [pscustomobject]@{
            Scope = 'Windows'
            Name = "DownKyi-$ExpectedVersion-1.win-x86.zip"
            Kind = 'zip'
            RuntimeIdentifier = 'win-x86'
            Manifest = 'publish-manifest-win-x86.json'
            Transport = $null
        },
        [pscustomobject]@{
            Scope = 'LinuxX64'
            Name = "DownKyi-${ExpectedVersion}_linux_self-contained.x86_64.AppImage"
            Kind = 'AppImage'
            RuntimeIdentifier = 'linux-x64'
            Manifest = 'publish-manifest-linux-x64-AppImage.json'
            Transport = 'appimage-x64.transport.tar'
        },
        [pscustomobject]@{
            Scope = 'LinuxX64'
            Name = "downkyi_${ExpectedVersion}_linux_self-contained_amd64.deb"
            Kind = 'deb'
            RuntimeIdentifier = 'linux-x64'
            Manifest = 'publish-manifest-linux-x64-deb.json'
            Transport = $null
        },
        [pscustomobject]@{
            Scope = 'LinuxX64'
            Name = "downkyi_${ExpectedVersion}_linux_self-contained.x86_64.rpm"
            Kind = 'rpm'
            RuntimeIdentifier = 'linux-x64'
            Manifest = 'publish-manifest-linux-x64-rpm.json'
            Transport = $null
        },
        [pscustomobject]@{
            Scope = 'LinuxArm64'
            Name = "DownKyi-${ExpectedVersion}_linux_self-contained.aarch64.AppImage"
            Kind = 'AppImage'
            RuntimeIdentifier = 'linux-arm64'
            Manifest = 'publish-manifest-linux-arm64-AppImage.json'
            Transport = 'appimage-arm64.transport.tar'
        },
        [pscustomobject]@{
            Scope = 'LinuxArm64'
            Name = "downkyi_${ExpectedVersion}_linux_self-contained_arm64.deb"
            Kind = 'deb'
            RuntimeIdentifier = 'linux-arm64'
            Manifest = 'publish-manifest-linux-arm64-deb.json'
            Transport = $null
        },
        [pscustomobject]@{
            Scope = 'MacOSX64'
            Name = "DownKyi-$ExpectedVersion-osx-x64.dmg"
            Kind = 'dmg'
            RuntimeIdentifier = 'osx-x64'
            Manifest = 'publish-manifest-osx-x64.json'
            Transport = $null
        },
        [pscustomobject]@{
            Scope = 'MacOSArm64'
            Name = "DownKyi-$ExpectedVersion-osx-arm64.dmg"
            Kind = 'dmg'
            RuntimeIdentifier = 'osx-arm64'
            Manifest = 'publish-manifest-osx-arm64.json'
            Transport = $null
        }
    )
}

function Get-VerificationArchiveName {
    param([Parameter(Mandatory)][string]$ExpectedVersion)

    "DownKyi-$ExpectedVersion-verification.zip"
}

function Get-ReleaseArtifactPattern {
    param([Parameter(Mandatory)][string[]]$Names)

    if ($Names -cnotmatch '\A[A-Za-z0-9._-]+\z' -or
        @($Names | Sort-Object -Unique).Count -ne $Names.Count) {
        throw 'Expected distinct, literal release artifact names.'
    }
    if ($Names.Count -eq 1) {
        return $Names[0]
    }
    return '{' + ($Names -join ',') + '}'
}

function Get-ReleaseBuildPlan {
    param([Parameter(Mandatory)][string]$ExpectedVersion)

    $release = & (Join-Path $PSScriptRoot 'resolve-release-version.ps1') -Version $ExpectedVersion
    $runners = [ordered]@{
        Windows = 'windows-latest'
        LinuxX64 = 'ubuntu-22.04'
        LinuxArm64 = 'ubuntu-24.04-arm'
        MacOSX64 = 'macos-15-intel'
        MacOSArm64 = 'macos-15'
    }

    $targets = foreach ($package in Get-ReleasePackageCatalog -ExpectedVersion $ExpectedVersion) {
        if (-not $runners.Contains($package.Scope)) {
            throw "No validation runner for $($package.Scope)."
        }
        $target = [ordered]@{
            scope = $package.Scope
            cpu = $package.RuntimeIdentifier.Split('-')[-1]
            kind = $package.Kind
            name = $package.Name
            manifest = $package.Manifest
            transport = $package.Transport
            artifact = if ($package.Transport) {
                $package.Transport -creplace '\.transport\.tar$', '-transport'
            } else {
                $package.Name
            }
        }
        if ($package.Scope.StartsWith('Linux')) {
            $target.nativeName = $package.Name.Replace(
                "$($release.Version)_linux_self-contained", "$($release.NativePackageVersion)-1")
        }
        if ($package.Scope.StartsWith('MacOS')) {
            $target.os = $runners[$package.Scope]
        }
        [pscustomobject]$target
    }

    $linux = @($targets | Where-Object scope -CLike 'Linux*')
    $linuxRuntimes = foreach ($cpu in $linux.cpu | Sort-Object -Unique) {
        [pscustomobject]@{
            cpu = $cpu
            runner = if ($cpu -ceq 'arm64') { 'ubuntu-26.04-arm' } else { 'ubuntu-26.04' }
        }
    }

    $validation = @(
        [pscustomobject]@{ scope = 'Inventory'; os = 'ubuntu-22.04'; pattern = '*' }
        foreach ($scope in $runners.Keys) {
            $packages = @($targets | Where-Object scope -CEQ $scope)
            [pscustomobject]@{
                scope = $scope
                os = $runners[$scope]
                pattern = Get-ReleaseArtifactPattern -Names $packages.artifact
            }
        }
    )

    [pscustomobject]@{
        release = $release
        matrices = [ordered]@{
            windows = @{ include = @($targets | Where-Object scope -CEQ 'Windows') }
            linuxRuntime = @{ include = @($linuxRuntimes) }
            linux = @{ include = $linux }
            linuxArm64 = @{ include = @($linux | Where-Object scope -CEQ 'LinuxArm64') }
            macos = @{ include = @($targets | Where-Object scope -CLike 'MacOS*') }
            validation = @{ include = $validation }
        }
    }
}
