using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace DownKyi.Architecture.Tests;

[Collection(PowerShellProcessTestGroup.Name)]
public sealed class ReleaseSafetyRegressionTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string RepositoryVersion =
        File.ReadAllText(Path.Combine(RepositoryRoot, "version.txt")).Trim();
    private static readonly string RepositoryNativeVersion = RepositoryVersion.Replace("-", "~", StringComparison.Ordinal);

    [Theory]
    [InlineData("1.11.1", "1.11.1", "1.11.1", false, "v1.11.1")]
    [InlineData("1.11.2-beta.1", "1.11.2", "1.11.2~beta.1", true, "v1.11.2 Beta 1")]
    [InlineData("1.11.2-beta.2", "1.11.2", "1.11.2~beta.2", true, "v1.11.2 Beta 2")]
    public void ReleaseVersionResolvesStableAndBetaPackageIdentity(
        string version, string core, string nativeVersion, bool prerelease, string name)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var wrapper = Path.Combine(root, "resolve.ps1");
            File.WriteAllText(wrapper, "param($Script, $Version)\n& $Script -Version $Version | ConvertTo-Json -Compress\n");
            var resolver = Path.Combine(RepositoryRoot, "script", "resolve-release-version.ps1");
            var result = RunPowerShell(wrapper, ["-Script", resolver, "-Version", version], root);
            Assert.Equal(0, result.ExitCode);
            using var json = JsonDocument.Parse(result.StandardOutput);
            Assert.Equal(core, json.RootElement.GetProperty("CoreVersion").GetString());
            Assert.Equal(nativeVersion, json.RootElement.GetProperty("NativePackageVersion").GetString());
            Assert.Equal(prerelease, json.RootElement.GetProperty("IsPrerelease").GetBoolean());
            Assert.Equal(name, json.RootElement.GetProperty("ReleaseName").GetString());

            File.WriteAllText(Path.Combine(root, "version.txt"), version);
            var validator = Path.Combine(RepositoryRoot, "script", "validate-release-version.ps1");
            Assert.Equal(0, RunPowerShell(validator, ["-RepositoryRoot", root, "-GitRef", $"refs/tags/v{version}"], root).ExitCode);
            Assert.NotEqual(0, RunPowerShell(validator, ["-RepositoryRoot", root, "-GitRef", "refs/tags/v0.0.0"], root).ExitCode);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData("1.11.2 Beta 1")]
    [InlineData("1.11.2-beta.0")]
    [InlineData("1.11.2-beta.01")]
    [InlineData("1.11.2-rc.1")]
    [InlineData("01.11.2")]
    public void ReleaseVersionRejectsUnsupportedOrInvalidVersions(string version)
    {
        var resolver = Path.Combine(RepositoryRoot, "script", "resolve-release-version.ps1");
        Assert.NotEqual(0, RunPowerShell(resolver, ["-Version", version], RepositoryRoot).ExitCode);
    }

    [Fact]
    public void GenericReleaseWorkflowInvokesFailClosedReleaseGates()
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot, ".github", "workflows", "build.yml"));
        var packageValidator = File.ReadAllText(
            Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1"));
        var buildArtifactValidator = File.ReadAllText(
            Path.Combine(RepositoryRoot, "script", "validate-build-run-artifacts.ps1"));

        Assert.Contains("validate-release-subject.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("./script/read-release-notes.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "release_body: ${{ steps.release-notes.outputs.content }}",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("body: ${{ needs.prepare-release.outputs.release_body }}", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("git-cliff", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain($"v{RepositoryVersion}", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain($"'{RepositoryVersion}'", packageValidator, StringComparison.Ordinal);
        Assert.Contains("resolve-v112-macos-trust.ps1", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("HAS_MACOS_SIGNING: ${{ secrets.", workflow, StringComparison.Ordinal);
        foreach (var jobName in new[] { "build-windows", "build-linux", "validate-linux-arm64" })
        {
            var job = GetWorkflowJob(workflow, jobName);
            Assert.Contains("validate-release-package.ps1", job, StringComparison.Ordinal);
            Assert.Contains("-ExpectedManifestPath", job, StringComparison.Ordinal);
        }
        Assert.Contains("./validate-dmg-package.sh \\", workflow, StringComparison.Ordinal);
        Assert.Contains("ubuntu-24.04-arm", workflow, StringComparison.Ordinal);
        Assert.Contains("validate-linux-arm64:", workflow, StringComparison.Ordinal);
        Assert.Contains("linux-arm64-${{ matrix.kind }}.candidate.internal.transport.tar", workflow, StringComparison.Ordinal);
        Assert.Contains("path: ${{ matrix.transport }}", workflow, StringComparison.Ordinal);
        Assert.Contains("pre-release-validation:", workflow, StringComparison.Ordinal);
        Assert.Contains("validate-build-run-artifacts.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("Transported AppImage lost non-owner execute permission", buildArtifactValidator, StringComparison.Ordinal);
        Assert.Contains("Downloaded release package does not match its SHA-256 sidecar", buildArtifactValidator, StringComparison.Ordinal);
        Assert.Contains("'--appimage-extract'", packageValidator, StringComparison.Ordinal);
        Assert.Contains("LinkType -ceq 'SymbolicLink'", packageValidator, StringComparison.Ordinal);
        Assert.Contains("usr/bin/DownKyi", packageValidator, StringComparison.Ordinal);
        Assert.Contains("Test-ElfFile", packageValidator, StringComparison.Ordinal);
        Assert.Contains("application-initialization-timeout", packageValidator, StringComparison.Ordinal);
        Assert.Contains("process-cleanup-timeout", packageValidator, StringComparison.Ordinal);
        Assert.Contains("*.failure-*", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "Assert-LinuxBinaryArchitecture -Path $executable",
            packageValidator,
            StringComparison.Ordinal);
        Assert.DoesNotContain("& 7z", packageValidator, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedReadbackRecoversOnlyFromTransientReadsUsingTheOriginalAssembly()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var artifacts = Directory.CreateDirectory(Path.Combine(root, "writer", "artifacts")).FullName;
            WriteBuildArtifactInventoryFixture(artifacts);
            var wrapper = Path.Combine(root, "readback.ps1");
            File.WriteAllText(wrapper, """
                param($Scripts, $Version)
                $ErrorActionPreference = 'Stop'
                $env:GITHUB_REPOSITORY = 'test/repo'
                $env:GITHUB_RUN_ID = '987'
                $env:GITHUB_RUN_ATTEMPT = '1'
                $env:GITHUB_REF_NAME = "v$Version"
                $env:GITHUB_SHA = 'a' * 40
                $env:GH_TOKEN = 'test-only'
                . "$Scripts/release-asset-evidence.ps1"
                Set-Location -LiteralPath writer
                & "$Scripts/assemble-release-assets.ps1" -ArtifactsDirectory artifacts -ExpectedVersion $Version -OutputDirectory public
                $hash = Write-ReleaseEvidence -AssetDirectory public -OutputPath original.json
                $assets = @(Get-ChildItem public -File | ForEach-Object {
                    @{ name = $_.Name; size = $_.Length; digest = 'sha256:' + (Get-FileHash -LiteralPath $_.FullName).Hash }
                })
                $global:release = @{
                    tag_name = "v$Version"; draft = $false; prerelease = $Version.Contains('-beta.')
                    immutable = $true; assets = $assets
                }
                Rename-Item -LiteralPath public -NewName unavailable
                $env:GITHUB_RUN_ATTEMPT = '2'

                function Start-Sleep { $global:delays++ }
                function Invoke-WebRequest {
                    param($Method, $Uri, $Headers)
                    $global:reads++
                    if ($Method -cne 'Get' -or $Uri -cne "https://api.github.com/repos/test/repo/releases/tags/v$Version") {
                        throw 'Expected only a GET for the original release tag.'
                    }
                    if ($global:scenario -eq 'timeout' -and $global:reads -eq 1) {
                        throw [TimeoutException]::new()
                    }
                    $status = switch ($global:scenario) {
                        'transient' { @(503, 429, 200)[$global:reads - 1] }
                        'offline' { 503 }
                        'forbidden' { 403 }
                        default { 200 }
                    }
                    $body = $global:release | ConvertTo-Json -Depth 5
                    if ($global:scenario -eq 'digest') { $body = $body.Replace('sha256:', 'sha256:0') }
                    if ($global:scenario -eq 'malformed') { $body = '{' }
                    @{ StatusCode = $status; Content = $body }
                }

                function Test-Readback($Case, $Attempts, $Success) {
                    $global:scenario = $Case
                    $global:reads = 0
                    $global:delays = 0
                    $evidence = Get-Content -LiteralPath original.json -Raw | ConvertFrom-Json
                    switch ($Case) {
                        'commit' { $evidence.commit = 'b' * 40 }
                        'tag' { $evidence.tag = 'v0.0.0' }
                        'repository' { $evidence.repository = 'other/repo' }
                        'run' { $evidence.runId = '988' }
                        'missing' { $evidence.assets = $evidence.assets[1..9] }
                        'duplicate' { $evidence.assets[1] = $evidence.assets[0] }
                    }
                    $path = 'original.json'
                    $expectedHash = $hash
                    if ($Attempts -eq 0) {
                        $path = 'changed.json'
                        $evidence | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $path -NoNewline
                        if ($Case -ne 'tampered') { $expectedHash = (Get-FileHash $path).Hash }
                    }
                    $failure = $null
                    try {
                        & "$Scripts/verify-published-release.ps1" -EvidencePath $path -EvidenceSha256 $expectedHash -ExpectedTag "v$Version"
                    }
                    catch { $failure = $_.Exception.Message }
                    if (($null -eq $failure) -ne $Success -or $global:reads -ne $Attempts -or
                        $global:delays -ne [Math]::Max(0, $Attempts - 1)) {
                        throw "$Case failed with $global:reads read(s), $global:delays delay(s). $failure"
                    }
                }

                Test-Readback 'success' 1 $true
                Test-Readback 'transient' 3 $true
                Test-Readback 'timeout' 2 $true
                Test-Readback 'offline' 3 $false
                foreach ($case in 'forbidden', 'digest', 'malformed') { Test-Readback $case 1 $false }
                foreach ($case in 'commit', 'tag', 'repository', 'run', 'tampered', 'missing', 'duplicate') {
                    Test-Readback $case 0 $false
                }
                """);
            var result = RunPowerShell(wrapper, [Path.Combine(RepositoryRoot, "script"), RepositoryVersion], root);
            Assert.True(result.ExitCode == 0, NormalizeDiagnostic(result));
            Assert.False(Directory.Exists(Path.Combine(root, "public")));
            Assert.True(File.Exists(Path.Combine(root, "writer", "unavailable", $"DownKyi-{RepositoryVersion}-verification.zip")));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void EveryBuildTargetProducesACanonicalChecksum()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var packages = WriteBuildArtifactInventoryFixture(root);
            var wrapper = Path.Combine(root, "checksum-all.ps1");
            File.WriteAllText(wrapper, """
                param($Scripts, $Version)
                $ErrorActionPreference = 'Stop'
                $plan = & "$Scripts/resolve-release-plan.ps1" -ExpectedVersion $Version -View BuildPlan
                foreach ($platform in 'windows', 'linux', 'macos') {
                    foreach ($target in $plan.matrices[$platform].include) {
                        & "$Scripts/write-package-checksum.ps1" -PackagePath $target.name
                    }
                }
                """);

            var result = RunPowerShell(wrapper, [Path.Combine(RepositoryRoot, "script"), RepositoryVersion], root);
            Assert.True(result.ExitCode == 0, NormalizeDiagnostic(result));
            foreach (var package in packages)
            {
                var path = Path.Combine(root, package.Name);
                var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
                Assert.Equal($"{hash}  {package.Name}{Environment.NewLine}", File.ReadAllText($"{path}.sha256"));
            }
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void PlatformDownloadsAcceptMoreThanThreeLiteralNamesAndRejectGlobs()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var wrapper = Path.Combine(root, "pattern.ps1");
            File.WriteAllText(wrapper, """
                param($Catalog, $Last)
                $ErrorActionPreference = 'Stop'
                . $Catalog
                Get-ReleaseArtifactPattern -Names @('one', 'two', 'three', $Last)
                """);
            var catalog = Path.Combine(RepositoryRoot, "script", "release-package-catalog.ps1");
            var valid = RunPowerShell(wrapper, [catalog, "four"], root);
            Assert.Equal(0, valid.ExitCode);
            Assert.Equal("{one,two,three,four}", valid.StandardOutput.Trim());
            Assert.NotEqual(0, RunPowerShell(wrapper, [catalog, "*.deb"], root).ExitCode);
            Assert.NotEqual(0, RunPowerShell(wrapper, [catalog, "one"], root).ExitCode);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void LinuxPackageRequiresOneExactName(bool expected, bool extra, bool succeeds)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string name = "downkyi_9.8.7~beta.2-1_arm64.deb";
            File.WriteAllText(Path.Combine(root, "expected-publish-manifest-linux-arm64.json"), "{}");
            if (expected)
            {
                File.WriteAllText(Path.Combine(root, name), "package");
            }

            if (extra)
            {
                File.WriteAllText(Path.Combine(root, "other_arm64.deb"), "other");
            }

            var result = RunPowerShell(Path.Combine(RepositoryRoot, "script", "get-linux-package.ps1"),
                ["-Directory", root, "-ExpectedName", name], root);
            Assert.Equal(succeeds, result.ExitCode == 0);
            if (!succeeds)
            {
                Assert.Contains("Expected exactly one", NormalizeDiagnostic(result), StringComparison.Ordinal);
            }
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void PackageChecksumWriterProducesCanonicalSidecarAndFailsClosed()
    {
        var root = CreateTemporaryDirectory();
        var writer = Path.Combine(RepositoryRoot, "script", "write-package-checksum.ps1");
        var package = Path.Combine(root, "fixture package.zip");
        var content = "release package fixture"u8.ToArray();

        try
        {
            File.WriteAllBytes(package, content);
            var result = RunPowerShell(writer, ["-PackagePath", package], root);

            Assert.Equal(0, result.ExitCode);
            var expectedHash = Convert.ToHexStringLower(SHA256.HashData(content));
            Assert.Equal(
                $"{expectedHash}  {Path.GetFileName(package)}{Environment.NewLine}",
                File.ReadAllText($"{package}.sha256"));

            var missingPackage = Path.Combine(root, "missing.zip");
            var missingResult = RunPowerShell(writer, ["-PackagePath", missingPackage], root);
            Assert.NotEqual(0, missingResult.ExitCode);
            Assert.False(File.Exists($"{missingPackage}.sha256"));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData("\n", false, false)]
    [InlineData("\r\n", true, false)]
    [InlineData("\n", true, true)]
    public void ReleaseNotesPreserveOnlyTheRequestedVersion(string newline, bool linkedHeading, bool lastSection)
    {
        var root = CreateTemporaryDirectory();
        var reader = Path.Combine(RepositoryRoot, "script", "read-release-notes.ps1");
        var heading = linkedHeading
            ? "## [9.8.7](https://example.invalid/releases/v9.8.7) - 2026-10-24"
            : "## [9.8.7] - 2026-10-24";
        var expected = string.Join(newline,
            heading, "", "### Features", "",
            "- 中文說明、**粗體**、`code` 與 [連結](https://example.invalid)。", "",
            "### Bug Fixes", "", "- 保留原有換行與縮排。", "  第二行說明。");
        var changelog = "# 更新日志" + newline + newline +
            "## [Unreleased]" + newline + "- 尚未發布的內容。" + newline + newline +
            expected + newline + newline +
            (lastSection ? "" : "## [9.8.6] - 2026-10-20" + newline + "- 舊版本內容。");

        try
        {
            File.WriteAllText(Path.Combine(root, "version.txt"), "9.8.7");
            File.WriteAllText(Path.Combine(root, "CHANGELOG.md"), changelog, System.Text.Encoding.UTF8);
            var captureScript = Path.Combine(root, "capture-release-notes.ps1");
            var outputPath = Path.Combine(root, "release-notes.md");
            File.WriteAllText(captureScript, """
                param([string]$Reader, [string]$RepositoryRoot, [string]$OutputPath)
                $ErrorActionPreference = 'Stop'
                $notes = & $Reader -RepositoryRoot $RepositoryRoot
                Set-Content -LiteralPath $OutputPath -Value $notes -Encoding utf8 -NoNewline
                """);
            var result = RunPowerShell(
                captureScript, ["-Reader", reader, "-RepositoryRoot", root, "-OutputPath", outputPath], RepositoryRoot,
                new Dictionary<string, string> { ["GITHUB_REF"] = "refs/tags/v9.8.7" });

            Assert.True(result.ExitCode == 0, result.StandardError);
            Assert.Equal(expected, File.ReadAllText(outputPath));
            Assert.Equal(changelog, File.ReadAllText(Path.Combine(root, "CHANGELOG.md")));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData("## [9.8.70]\n- Different version.", "exactly one section")]
    [InlineData("## [9.8.7]\n- First.\n## [9.8.7](https://example.invalid)\n- Second.", "exactly one section")]
    [InlineData("## [9.8.7]\n\n", "has no release notes")]
    [InlineData("## [9.8.7]\n### Features\n\n### Bug Fixes\n<!-- pending -->\n", "has no release notes")]
    public void ReleaseNotesRejectMissingDuplicateOrEmptySections(string changelog, string diagnostic)
    {
        var root = CreateTemporaryDirectory();
        var reader = Path.Combine(RepositoryRoot, "script", "read-release-notes.ps1");

        try
        {
            File.WriteAllText(Path.Combine(root, "version.txt"), "9.8.7");
            File.WriteAllText(Path.Combine(root, "CHANGELOG.md"), changelog);
            var result = RunPowerShell(reader, ["-RepositoryRoot", root], RepositoryRoot);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains(diagnostic, NormalizeDiagnostic(result), StringComparison.Ordinal);
            Assert.True(string.IsNullOrWhiteSpace(result.StandardOutput));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void Arm64CandidatePromotionRejectsBrokenWorkflowTransitions()
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot, ".github", "workflows", "build.yml"));
        var arm64Validation = Assert.Single(
            ReleasePackageCatalogTestSupport.LoadValidationMatrix(RepositoryVersion).Include,
            target => target.Scope == "LinuxArm64");

        AssertArm64PromotionContract(workflow);
        Assert.Equal("ubuntu-24.04-arm", arm64Validation.Runner);
        Assert.Equal($"{{appimage-arm64-transport,downkyi_{RepositoryVersion}_linux_self-contained_arm64.deb}}",
            arm64Validation.Pattern);
        Assert.ThrowsAny<Exception>(() => AssertArm64PromotionContract(
            workflow.Replace(
                ", validate-linux-arm64,",
                ",",
                StringComparison.Ordinal)));
        Assert.ThrowsAny<Exception>(() => AssertArm64PromotionContract(
            workflow.Replace(
                "name: linux-arm64-${{ matrix.kind }}-candidate",
                "name: appimage-arm64-transport",
                StringComparison.Ordinal)));
        Assert.ThrowsAny<Exception>(() => AssertArm64PromotionContract(
            workflow.Replace(
                "path: candidate/*.failure-*",
                "path: candidate/missing-validation-diagnostics",
                StringComparison.Ordinal)));
        Assert.ThrowsAny<Exception>(() => AssertArm64PromotionContract(
            workflow.Replace(
                "            -Scope Inventory",
                "            -Scope Windows",
                StringComparison.Ordinal)));
    }

    [Fact]
    public void PupNetStandalonePackagingStagesOnlyTheCanonicalValidatedPayload()
    {
        var configuration = File.ReadAllText(
            Path.Combine(RepositoryRoot, "script", "pupnet", "DownKyi.pupnet.conf"));
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot, ".github", "workflows", "build.yml"));
        var windowsPackages = GetWorkflowJob(workflow, "build-windows");
        var linuxPublish = GetWorkflowJob(workflow, "build-linux-publish");
        var linuxPackages = GetWorkflowJob(workflow, "build-linux");
        var root = CreateTemporaryDirectory();
        var source = Path.Combine(root, "canonical");
        var destination = Path.Combine(root, "pupnet-staging");

        Assert.Contains("DotnetProjectPath = NONE", configuration, StringComparison.Ordinal);
        Assert.Contains("DotnetPostPublish = stage-canonical-publish.sh", configuration, StringComparison.Ordinal);
        Assert.Contains("DotnetPostPublishOnWindows = stage-canonical-publish.cmd", configuration, StringComparison.Ordinal);
        Assert.DoesNotContain("DotnetPublishArgs", configuration, StringComparison.Ordinal);
        foreach (var producer in new[] { windowsPackages, linuxPublish })
        {
            Assert.Contains("- name: Build canonical publish", producer, StringComparison.Ordinal);
            Assert.Contains("- name: Finalize and validate canonical publish payload", producer, StringComparison.Ordinal);
        }
        Assert.Contains("CANONICAL_PUBLISH_DIRECTORY:", windowsPackages, StringComparison.Ordinal);
        Assert.Contains("CANONICAL_PUBLISH_DIRECTORY:", linuxPackages, StringComparison.Ordinal);
        Assert.Contains("linux-${{ matrix.cpu }}.canonical-publish.internal.transport.tar", linuxPublish, StringComparison.Ordinal);
        Assert.Contains("linux-${{ matrix.cpu }}.canonical-publish.internal.transport.tar", linuxPackages, StringComparison.Ordinal);
        Assert.Contains("dotnet publish ./src/DownKyi/DownKyi.csproj", linuxPublish, StringComparison.Ordinal);
        Assert.Contains("fromJSON(needs.prepare-release.outputs.matrices).linuxRuntime", linuxPublish, StringComparison.Ordinal);
        Assert.DoesNotContain("kind: [ AppImage, deb, rpm ]", linuxPublish, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet publish ./src/DownKyi/DownKyi.csproj", linuxPackages, StringComparison.Ordinal);
        Assert.Contains("build-linux-publish", JobDependencies(linuxPackages));
        Assert.Contains("ubuntu-22.04-arm", linuxPublish, StringComparison.Ordinal);
        Assert.Contains("tools/linux_arm64/protoc", workflow, StringComparison.Ordinal);
        Assert.Contains("file artifacts/publish/linux-arm64/DownKyi | grep -qi 'ELF.*aarch64'", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("p7zip-full", workflow, StringComparison.Ordinal);

        try
        {
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);
            Directory.CreateDirectory(Path.Combine(source, "nested"));
            File.WriteAllBytes(Path.Combine(source, "payload.bin"), [0, 1, 2, 3, 255]);
            File.WriteAllText(Path.Combine(source, "nested", "LICENSE"), "canonical-license");

            IReadOnlyDictionary<string, string> environment = new Dictionary<string, string>
            {
                ["CANONICAL_PUBLISH_DIRECTORY"] = source,
                ["BUILD_APP_BIN"] = destination
            };
            ProcessResult result;
            if (OperatingSystem.IsWindows())
            {
                result = RunProcess(
                    "cmd.exe",
                    ["/c", Path.Combine(RepositoryRoot, "script", "pupnet", "stage-canonical-publish.cmd")],
                    root,
                    environment);
            }
            else
            {
                result = RunProcess(
                    Path.Combine(RepositoryRoot, "script", "pupnet", "stage-canonical-publish.sh"),
                    [],
                    root,
                    environment);
            }

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(
                File.ReadAllBytes(Path.Combine(source, "payload.bin")),
                File.ReadAllBytes(Path.Combine(destination, "payload.bin")));
            Assert.Equal(
                "canonical-license",
                File.ReadAllText(Path.Combine(destination, "nested", "LICENSE")));

            ProcessResult secondResult;
            if (OperatingSystem.IsWindows())
            {
                secondResult = RunProcess(
                    "cmd.exe",
                    ["/c", Path.Combine(RepositoryRoot, "script", "pupnet", "stage-canonical-publish.cmd")],
                    root,
                    environment);
            }
            else
            {
                secondResult = RunProcess(
                    Path.Combine(RepositoryRoot, "script", "pupnet", "stage-canonical-publish.sh"),
                    [],
                    root,
                    environment);
            }
            Assert.NotEqual(0, secondResult.ExitCode);
            Assert.Contains("must be empty", NormalizeDiagnostic(secondResult), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void ReleaseTagProvenanceAllowsFrozenMainAndRejectsLightweightAndNonMainTags()
    {
        var root = CreateTemporaryDirectory();
        var remote = Path.Combine(root, "remote.git");
        var repository = Path.Combine(root, "repository");
        var validator = Path.Combine(RepositoryRoot, "script", "validate-release-subject.ps1");
        var releaseTag = $"v{RepositoryVersion}";

        try
        {
            RunRequired("git", ["init", "--bare", remote], root);
            RunRequired("git", ["init", "-b", "main", repository], root);
            RunRequired("git", ["config", "user.name", "Release Fixture"], repository);
            RunRequired("git", ["config", "user.email", "release-fixture@example.invalid"], repository);
            File.WriteAllText(Path.Combine(repository, "fixture.txt"), "main");
            File.WriteAllText(Path.Combine(repository, "version.txt"), RepositoryVersion);
            RunRequired("git", ["add", "fixture.txt", "version.txt"], repository);
            RunRequired("git", ["commit", "-m", "main fixture"], repository);
            RunRequired("git", ["remote", "add", "origin", remote], repository);
            RunRequired("git", ["push", "-u", "origin", "main"], repository);
            var mainCommit = RunRequired("git", ["rev-parse", "HEAD"], repository).StandardOutput.Trim();

            RunRequired("git", ["tag", "-a", releaseTag, "-m", releaseTag], repository);
            var valid = RunPowerShell(
                validator,
                ["-SubjectDirectory", repository, "-ReleaseVersion", releaseTag, "-SubjectSha", mainCommit],
                repository);
            Assert.Equal(0, valid.ExitCode);

            File.AppendAllText(Path.Combine(repository, "fixture.txt"), "\nnext release");
            RunRequired("git", ["add", "fixture.txt"], repository);
            RunRequired("git", ["commit", "-m", "next release fixture"], repository);
            RunRequired("git", ["push", "origin", "main"], repository);
            var advancedMain = RunRequired("git", ["rev-parse", "HEAD"], repository).StandardOutput.Trim();
            Assert.NotEqual(mainCommit, advancedMain);
            RunRequired("git", ["checkout", "--detach", mainCommit], repository);
            var frozenMain = RunPowerShell(
                validator,
                ["-SubjectDirectory", repository, "-ReleaseVersion", releaseTag, "-SubjectSha", mainCommit],
                repository);
            Assert.Equal(0, frozenMain.ExitCode);
            RunRequired("git", ["switch", "main"], repository);

            RunRequired("git", ["tag", "-d", releaseTag], repository);
            RunRequired("git", ["tag", releaseTag], repository);
            var lightweight = RunPowerShell(
                validator,
                ["-SubjectDirectory", repository, "-ReleaseVersion", releaseTag, "-SubjectSha", advancedMain],
                repository);
            Assert.NotEqual(0, lightweight.ExitCode);
            Assert.Contains("annotated tag", NormalizeDiagnostic(lightweight), StringComparison.OrdinalIgnoreCase);

            RunRequired("git", ["tag", "-d", releaseTag], repository);
            File.WriteAllText(Path.Combine(repository, "version.txt"), "0.0.0");
            RunRequired("git", ["add", "version.txt"], repository);
            RunRequired("git", ["commit", "-m", "mismatched version fixture"], repository);
            RunRequired("git", ["push", "origin", "main"], repository);
            var mismatchedMainCommit = RunRequired("git", ["rev-parse", "HEAD"], repository).StandardOutput.Trim();
            RunRequired("git", ["tag", "-a", releaseTag, "-m", releaseTag], repository);
            var mismatchedVersion = RunPowerShell(
                validator,
                ["-SubjectDirectory", repository, "-ReleaseVersion", releaseTag, "-SubjectSha", mismatchedMainCommit],
                repository);
            Assert.NotEqual(0, mismatchedVersion.ExitCode);
            Assert.Contains("does not match version.txt", NormalizeDiagnostic(mismatchedVersion), StringComparison.Ordinal);

            File.WriteAllText(Path.Combine(repository, "version.txt"), RepositoryVersion);
            RunRequired("git", ["add", "version.txt"], repository);
            RunRequired("git", ["commit", "-m", "restore release version fixture"], repository);
            RunRequired("git", ["push", "origin", "main"], repository);

            RunRequired("git", ["checkout", "-b", "release-fixture"], repository);
            File.AppendAllText(Path.Combine(repository, "fixture.txt"), "\nrelease-only");
            RunRequired("git", ["add", "fixture.txt"], repository);
            RunRequired("git", ["commit", "-m", "release-only fixture"], repository);
            var releaseOnlyCommit = RunRequired("git", ["rev-parse", "HEAD"], repository).StandardOutput.Trim();
            RunRequired("git", ["tag", "-f", "-a", releaseTag, "-m", releaseTag], repository);
            var remoteMain = RunRequired("git", ["rev-parse", "refs/remotes/origin/main"], repository).StandardOutput.Trim();
            Assert.NotEqual(remoteMain, releaseOnlyCommit);
            Assert.Equal("tag", RunRequired("git", ["cat-file", "-t", releaseTag], repository).StandardOutput.Trim());
            Assert.Equal(releaseOnlyCommit, RunRequired("git", ["rev-list", "-n", "1", releaseTag], repository).StandardOutput.Trim());
            Assert.Equal(RepositoryVersion, File.ReadAllText(Path.Combine(repository, "version.txt")));
            var nonMain = RunPowerShell(
                validator,
                ["-SubjectDirectory", repository, "-ReleaseVersion", releaseTag, "-SubjectSha", releaseOnlyCommit],
                repository);
            Assert.NotEqual(0, nonMain.ExitCode);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void ReleaseTagProvenanceRejectsMergedFeatureCommitOutsideMainFirstParentHistory()
    {
        var root = CreateTemporaryDirectory();
        var remote = Path.Combine(root, "remote.git");
        var repository = Path.Combine(root, "repository");
        var validator = Path.Combine(RepositoryRoot, "script", "validate-release-subject.ps1");
        var releaseTag = $"v{RepositoryVersion}";

        try
        {
            RunRequired("git", ["init", "--bare", remote], root);
            RunRequired("git", ["init", "-b", "main", repository], root);
            RunRequired("git", ["config", "user.name", "Release Fixture"], repository);
            RunRequired("git", ["config", "user.email", "release-fixture@example.invalid"], repository);
            File.WriteAllText(Path.Combine(repository, "version.txt"), RepositoryVersion);
            File.WriteAllText(Path.Combine(repository, "fixture.txt"), "main");
            RunRequired("git", ["add", "version.txt", "fixture.txt"], repository);
            RunRequired("git", ["commit", "-m", "main fixture"], repository);
            RunRequired("git", ["remote", "add", "origin", remote], repository);
            RunRequired("git", ["push", "-u", "origin", "main"], repository);

            RunRequired("git", ["checkout", "-b", "feature-fixture"], repository);
            File.WriteAllText(Path.Combine(repository, "feature.txt"), "feature");
            RunRequired("git", ["add", "feature.txt"], repository);
            RunRequired("git", ["commit", "-m", "feature fixture"], repository);
            var featureCommit = RunRequired("git", ["rev-parse", "HEAD"], repository).StandardOutput.Trim();

            RunRequired("git", ["switch", "main"], repository);
            File.WriteAllText(Path.Combine(repository, "integration.txt"), "main integration");
            RunRequired("git", ["add", "integration.txt"], repository);
            RunRequired("git", ["commit", "-m", "main integration fixture"], repository);
            RunRequired(
                "git",
                ["merge", "--no-ff", "feature-fixture", "-m", "merge feature fixture"],
                repository);
            var mergedMain = RunRequired("git", ["rev-parse", "HEAD"], repository).StandardOutput.Trim();
            RunRequired("git", ["push", "origin", "main"], repository);
            RunRequired("git", ["merge-base", "--is-ancestor", featureCommit, mergedMain], repository);

            RunRequired("git", ["tag", "-a", releaseTag, featureCommit, "-m", releaseTag], repository);
            RunRequired("git", ["checkout", "--detach", featureCommit], repository);
            var result = RunPowerShell(
                validator,
                ["-SubjectDirectory", repository, "-ReleaseVersion", releaseTag, "-SubjectSha", featureCommit],
                repository);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("first-parent history", NormalizeDiagnostic(result), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void ReleasePackageValidationRejectsMutatedZipContents()
    {
        var root = CreateTemporaryDirectory();
        var runtime = Path.Combine(root, "runtime");
        Directory.CreateDirectory(Path.Combine(runtime, "ffmpeg"));
        var validator = Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1");

        try
        {
            File.Copy(typeof(ReleaseSafetyRegressionTests).Assembly.Location, Path.Combine(runtime, "DownKyi.dll"));
            WritePeFile(Path.Combine(runtime, "DownKyi.exe"), 0x8664);
            var ffmpeg = Path.Combine(runtime, "ffmpeg", "ffmpeg.exe");
            WritePeFile(ffmpeg, 0x8664);
            WritePeFile(Path.Combine(runtime, "ffmpeg", "ffprobe.exe"), 0x8664);
            File.WriteAllText(Path.Combine(runtime, "DownKyi.deps.json"), "{\"libraries\":{\"Avalonia.Themes.Fluent/fixture\":{}}}");
            WriteNonEmptyFile(Path.Combine(runtime, "Avalonia.Themes.Fluent.dll"));
            var desktopDependency = Path.Combine(runtime, "DownKyi.Desktop.dll");
            WriteNonEmptyFile(desktopDependency);
            var expectedManifest = Path.Combine(root, "expected-publish-manifest.json");
            var expected = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-publish-output.ps1"),
                [
                    "-PublishDirectory", runtime,
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedVersion", RepositoryVersion,
                    "-OutputPath", expectedManifest
                ],
                root);
            Assert.Equal(0, expected.ExitCode);

            var differentVersion = RepositoryVersion.Contains('-', StringComparison.Ordinal)
                ? RepositoryVersion.Split('-', 2)[0]
                : $"{RepositoryVersion}-beta.1";
            var wrongInformationalVersion = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-publish-output.ps1"),
                [
                    "-PublishDirectory", runtime,
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedVersion", differentVersion,
                    "-OutputPath", Path.Combine(root, "wrong-version-manifest.json")
                ],
                root);
            Assert.NotEqual(0, wrongInformationalVersion.ExitCode);
            Assert.Contains("informational version", NormalizeDiagnostic(wrongInformationalVersion), StringComparison.Ordinal);

            var comparedManifest = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-publish-output.ps1"),
                [
                    "-PublishDirectory", runtime,
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedVersion", RepositoryVersion,
                    "-OutputPath", Path.Combine(root, "compared-publish-manifest.json"),
                    "-ExpectedManifestPath", expectedManifest
                ],
                root);
            Assert.Equal(0, comparedManifest.ExitCode);

            File.AppendAllText(desktopDependency, "post-manifest-mutation");
            var comparedManifestDrift = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-publish-output.ps1"),
                [
                    "-PublishDirectory", runtime,
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedVersion", RepositoryVersion,
                    "-OutputPath", Path.Combine(root, "drifted-publish-manifest.json"),
                    "-ExpectedManifestPath", expectedManifest
                ],
                root);
            Assert.NotEqual(0, comparedManifestDrift.ExitCode);
            Assert.Contains("does not match the expected publish manifest", NormalizeDiagnostic(comparedManifestDrift), StringComparison.Ordinal);
            WriteNonEmptyFile(desktopDependency);

            var packagedUserData = Path.Combine(runtime, "Aria", ".rpc-stale.conf");
            Directory.CreateDirectory(Path.GetDirectoryName(packagedUserData)!);
            File.WriteAllText(packagedUserData, "user-specific-settings");
            var userDataResult = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-publish-output.ps1"),
                [
                    "-PublishDirectory", runtime,
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedVersion", RepositoryVersion,
                    "-OutputPath", Path.Combine(root, "user-data-manifest.json")
                ],
                root);
            Assert.NotEqual(0, userDataResult.ExitCode);
            Assert.Contains("contains user data paths", NormalizeDiagnostic(userDataResult), StringComparison.Ordinal);
            Directory.Delete(Path.Combine(runtime, "Aria"), recursive: true);

            var validPackage = Path.Combine(root, "valid.zip");
            ZipFile.CreateFromDirectory(runtime, validPackage);
            var valid = RunPowerShell(
                validator,
                [
                    "-PackagePath", validPackage,
                    "-PackageKind", "zip",
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedManifestPath", expectedManifest,
                    "-OutputPath", Path.Combine(root, "valid-manifest.json")
                ],
                root);
            Assert.Equal(0, valid.ExitCode);

            File.Delete(desktopDependency);
            var omittedDependencyPackage = Path.Combine(root, "omitted-dependency.zip");
            ZipFile.CreateFromDirectory(runtime, omittedDependencyPackage);
            var omittedDependency = RunPowerShell(
                validator,
                [
                    "-PackagePath", omittedDependencyPackage,
                    "-PackageKind", "zip",
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedManifestPath", expectedManifest,
                    "-OutputPath", Path.Combine(root, "omitted-dependency-manifest.json")
                ],
                root);
            Assert.NotEqual(0, omittedDependency.ExitCode);
            Assert.Contains("does not match the validated publish manifest", NormalizeDiagnostic(omittedDependency), StringComparison.Ordinal);

            WriteNonEmptyFile(desktopDependency);
            File.AppendAllText(desktopDependency, "corrupted");
            var corruptedDependencyPackage = Path.Combine(root, "corrupted-dependency.zip");
            ZipFile.CreateFromDirectory(runtime, corruptedDependencyPackage);
            var corruptedDependency = RunPowerShell(
                validator,
                [
                    "-PackagePath", corruptedDependencyPackage,
                    "-PackageKind", "zip",
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedManifestPath", expectedManifest,
                    "-OutputPath", Path.Combine(root, "corrupted-dependency-manifest.json")
                ],
                root);
            Assert.NotEqual(0, corruptedDependency.ExitCode);
            Assert.Contains("does not match the validated publish manifest", NormalizeDiagnostic(corruptedDependency), StringComparison.Ordinal);
            WriteNonEmptyFile(desktopDependency);

            File.AppendAllText(ffmpeg, "substituted");
            var substitutedPackage = Path.Combine(root, "substituted.zip");
            ZipFile.CreateFromDirectory(runtime, substitutedPackage);
            var substituted = RunPowerShell(
                validator,
                [
                    "-PackagePath", substitutedPackage,
                    "-PackageKind", "zip",
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedManifestPath", expectedManifest,
                    "-OutputPath", Path.Combine(root, "substituted-manifest.json")
                ],
                root);
            Assert.NotEqual(0, substituted.ExitCode);
            Assert.Contains("does not match the validated publish manifest", NormalizeDiagnostic(substituted), StringComparison.Ordinal);
            WritePeFile(ffmpeg, 0x8664);

            WritePeFile(ffmpeg, 0x014c);
            var wrongArchitecturePackage = Path.Combine(root, "wrong-architecture.zip");
            ZipFile.CreateFromDirectory(runtime, wrongArchitecturePackage);
            var wrongArchitecture = RunPowerShell(
                validator,
                [
                    "-PackagePath", wrongArchitecturePackage,
                    "-PackageKind", "zip",
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedManifestPath", expectedManifest,
                    "-OutputPath", Path.Combine(root, "wrong-architecture-manifest.json")
                ],
                root);
            Assert.NotEqual(0, wrongArchitecture.ExitCode);
            Assert.Contains("does not match win-x64", NormalizeDiagnostic(wrongArchitecture), StringComparison.Ordinal);
            WritePeFile(ffmpeg, 0x8664);

            File.Delete(Path.Combine(runtime, "Avalonia.Themes.Fluent.dll"));
            var mutatedPackage = Path.Combine(root, "mutated.zip");
            ZipFile.CreateFromDirectory(runtime, mutatedPackage);
            var mutated = RunPowerShell(
                validator,
                [
                    "-PackagePath", mutatedPackage,
                    "-PackageKind", "zip",
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedManifestPath", expectedManifest,
                    "-OutputPath", Path.Combine(root, "mutated-manifest.json")
                ],
                root);
            Assert.NotEqual(0, mutated.ExitCode);
            Assert.Contains("Avalonia Fluent theme assembly", NormalizeDiagnostic(mutated), StringComparison.Ordinal);

            WriteNonEmptyFile(Path.Combine(runtime, "Avalonia.Themes.Fluent.dll"));
            File.Copy(typeof(string).Assembly.Location, Path.Combine(runtime, "DownKyi.dll"), overwrite: true);
            var wrongVersionPackage = Path.Combine(root, "wrong-version.zip");
            ZipFile.CreateFromDirectory(runtime, wrongVersionPackage);
            var wrongVersion = RunPowerShell(
                validator,
                [
                    "-PackagePath", wrongVersionPackage,
                    "-PackageKind", "zip",
                    "-RuntimeIdentifier", "win-x64",
                    "-ExpectedManifestPath", expectedManifest,
                    "-OutputPath", Path.Combine(root, "wrong-version-manifest.json")
                ],
                root);
            Assert.NotEqual(0, wrongVersion.ExitCode);
            Assert.Contains("does not match expected version", NormalizeDiagnostic(wrongVersion), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Theory]
    [InlineData(" ", "")]
    [InlineData("\t", "")]
    [InlineData("   ", "")]
    [InlineData("  ", " ")]
    [InlineData("  ", "\n\n")]
    [InlineData("  ", ".different")]
    public void InventoryAndAssemblyRejectNonCanonicalChecksumLines(string separator, string suffix)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var artifacts = Directory.CreateDirectory(Path.Combine(root, "artifacts")).FullName;
            var package = WriteBuildArtifactInventoryFixture(artifacts)[0];
            var path = Path.Combine(artifacts, package.Name);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            File.WriteAllText($"{path}.sha256", $"{hash}{separator}{package.Name}{suffix}");
            var output = Path.Combine(root, "public");

            var inventory = RunPowerShell(Path.Combine(RepositoryRoot, "script", "validate-build-run-artifacts.ps1"),
                ["-ArtifactDirectory", artifacts, "-Scope", "Inventory"], root);
            var assembly = RunPowerShell(Path.Combine(RepositoryRoot, "script", "assemble-release-assets.ps1"),
                ["-ArtifactsDirectory", artifacts, "-ExpectedVersion", RepositoryVersion, "-OutputDirectory", output], root);

            Assert.NotEqual(0, inventory.ExitCode);
            Assert.NotEqual(0, assembly.ExitCode);
            Assert.Contains("SHA-256 sidecar", NormalizeDiagnostic(inventory), StringComparison.Ordinal);
            Assert.Contains("SHA-256 sidecar", NormalizeDiagnostic(assembly), StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
            Assert.Empty(Directory.EnumerateDirectories(root, ".release-assets-*"));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void DownloadedBuildArtifactInventoryRecomputesChecksumsAndManifestIdentity()
    {
        var root = CreateTemporaryDirectory();
        var artifacts = Path.Combine(root, "artifacts");
        var output = Path.Combine(root, "validation");
        var validator = Path.Combine(RepositoryRoot, "script", "validate-build-run-artifacts.ps1");

        try
        {
            Directory.CreateDirectory(artifacts);
            var packages = WriteBuildArtifactInventoryFixture(artifacts);

            var valid = RunPowerShell(
                validator,
                ["-ArtifactDirectory", artifacts, "-Scope", "Inventory", "-OutputDirectory", output],
                root);
            Assert.Equal(0, valid.ExitCode);
            Assert.Contains("Validated 9 downloaded release package", valid.StandardOutput, StringComparison.Ordinal);

            var mutatedPackage = Path.Combine(artifacts, packages[0].Name);
            File.AppendAllText(mutatedPackage, "mutated-after-sidecar");
            var hashMismatch = RunPowerShell(
                validator,
                ["-ArtifactDirectory", artifacts, "-Scope", "Inventory", "-OutputDirectory", output],
                root);
            Assert.NotEqual(0, hashMismatch.ExitCode);
            Assert.Contains("does not match its SHA-256 sidecar", NormalizeDiagnostic(hashMismatch), StringComparison.Ordinal);

            var repairedHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(mutatedPackage)));
            File.WriteAllText($"{mutatedPackage}.sha256", $"{repairedHash}  {packages[0].Name}\n");
            File.WriteAllText(
                Path.Combine(artifacts, packages[0].Manifest),
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    runtimeIdentifier = packages[0].RuntimeIdentifier,
                    applicationVersion = "0.0.0",
                    files = new[] { new { path = "fixture.bin", bytes = 1, sha256 = new string('0', 64) } }
                }));
            var manifestMismatch = RunPowerShell(
                validator,
                ["-ArtifactDirectory", artifacts, "-Scope", "Inventory", "-OutputDirectory", output],
                root);
            Assert.NotEqual(0, manifestMismatch.ExitCode);
            Assert.Contains("manifest version does not match", NormalizeDiagnostic(manifestMismatch), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsMissingExecuteBits()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = CreateLinuxDebPackage(root, "amd64", includeExecuteBits: false);
            var result = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1"),
                [
                    "-PackagePath", package,
                    "-PackageKind", "deb",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", package + ".expected.json",
                    "-OutputPath", Path.Combine(root, "permission-manifest.json")
                ],
                root);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("not executable by a non-owner", NormalizeDiagnostic(result), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsArchitectureMismatch()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = CreateLinuxDebPackage(root, "amd64", includeExecuteBits: true);
            var result = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1"),
                [
                    "-PackagePath", package,
                    "-PackageKind", "deb",
                    "-RuntimeIdentifier", "linux-arm64",
                    "-ExpectedManifestPath", package + ".expected.json",
                    "-OutputPath", Path.Combine(root, "architecture-manifest.json")
                ],
                root);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("architecture amd64 does not match linux-arm64", NormalizeDiagnostic(result), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsOwnerOnlyExecuteBits()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = CreateLinuxDebPackage(
                root,
                "amd64",
                includeExecuteBits: true,
                ownerOnlyExecute: true);
            var result = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1"),
                [
                    "-PackagePath", package,
                    "-PackageKind", "deb",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", package + ".expected.json",
                    "-OutputPath", Path.Combine(root, "owner-only-manifest.json")
                ],
                root);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("not executable by a non-owner", NormalizeDiagnostic(result), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsCrossFormatBinary()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = CreateLinuxDebPackage(
                root,
                "amd64",
                includeExecuteBits: true,
                crossFormatExecutable: true);
            var result = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1"),
                [
                    "-PackagePath", package,
                    "-PackageKind", "deb",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", package + ".expected.json",
                    "-OutputPath", Path.Combine(root, "cross-format-manifest.json")
                ],
                root);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("does not match linux-x64", NormalizeDiagnostic(result), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsMixedElfArchitectures()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = CreateLinuxDebPackage(
                root,
                "amd64",
                includeExecuteBits: true,
                mixedArchitectureLibrary: true);
            var result = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1"),
                [
                    "-PackagePath", package,
                    "-PackageKind", "deb",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", package + ".expected.json",
                    "-OutputPath", Path.Combine(root, "mixed-elf-manifest.json")
                ],
                root);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("wrong-architecture-fixture.so", NormalizeDiagnostic(result), StringComparison.Ordinal);
            Assert.Contains("does not match linux-x64", NormalizeDiagnostic(result), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsMissingAppImageEntrypoint()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var validator = Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1");
            var brokenAppRunFixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "broken-app-run"),
                AppRunFixtureKind.RegularExitsImmediately);
            var brokenAppRun = RunPowerShell(
                validator,
                [
                    "-PackagePath", brokenAppRunFixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", brokenAppRunFixture.ExpectedManifest,
                    "-OutputPath", Path.Combine(root, "broken-app-run-manifest.json")
                ],
                root);
            Assert.NotEqual(0, brokenAppRun.ExitCode);
            Assert.Contains(
                "AppRun launch smoke exited before the application initialization marker",
                NormalizeDiagnostic(brokenAppRun),
                StringComparison.Ordinal);

            var wrongStubFixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "wrong-stub"),
                AppRunFixtureKind.ValidSymlink,
                outerRuntimeStaysRunning: false);
            var wrongStub = RunPowerShell(
                validator,
                [
                    "-PackagePath", wrongStubFixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", wrongStubFixture.ExpectedManifest,
                    "-OutputPath", Path.Combine(root, "wrong-stub-manifest.json")
                ],
                root);
            Assert.NotEqual(0, wrongStub.ExitCode);
            var wrongStubDiagnostic = NormalizeDiagnostic(wrongStub);
            Assert.Contains(
                "AppImage runtime launch smoke exited before the application",
                wrongStubDiagnostic,
                StringComparison.Ordinal);
            Assert.Contains(
                "initialization marker (exit code 0)",
                wrongStubDiagnostic,
                StringComparison.Ordinal);

            var mutatedFixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "missing"),
                AppRunFixtureKind.Missing);
            var mutated = RunPowerShell(
                validator,
                [
                    "-PackagePath", mutatedFixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", mutatedFixture.ExpectedManifest,
                    "-OutputPath", Path.Combine(root, "missing-appimage-manifest.json")
                ],
                root);
            Assert.NotEqual(0, mutated.ExitCode);
            Assert.Contains("entrypoint AppRun is missing", NormalizeDiagnostic(mutated), StringComparison.Ordinal);

            var missingTargetFixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "missing-target"),
                AppRunFixtureKind.MissingTarget);
            var missingTarget = RunPowerShell(
                validator,
                [
                    "-PackagePath", missingTargetFixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", missingTargetFixture.ExpectedManifest,
                    "-OutputPath", Path.Combine(root, "missing-target-manifest.json")
                ],
                root);
            Assert.NotEqual(0, missingTarget.ExitCode);
            Assert.Contains("symlink target does not exist", NormalizeDiagnostic(missingTarget), StringComparison.Ordinal);

            var wrongTargetFixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "wrong-target"),
                AppRunFixtureKind.WrongTarget);
            var wrongTarget = RunPowerShell(
                validator,
                [
                    "-PackagePath", wrongTargetFixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", wrongTargetFixture.ExpectedManifest,
                    "-OutputPath", Path.Combine(root, "wrong-target-manifest.json")
                ],
                root);
            Assert.NotEqual(0, wrongTarget.ExitCode);
            Assert.Contains("symlink target is incorrect", NormalizeDiagnostic(wrongTarget), StringComparison.Ordinal);

            var nonExecutableTargetFixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "non-executable-target"),
                AppRunFixtureKind.NonExecutableTarget);
            var nonExecutableTarget = RunPowerShell(
                validator,
                [
                    "-PackagePath", nonExecutableTargetFixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", nonExecutableTargetFixture.ExpectedManifest,
                    "-OutputPath", Path.Combine(root, "non-executable-target-manifest.json")
                ],
                root);
            Assert.NotEqual(0, nonExecutableTarget.ExitCode);
            Assert.Contains("symlink target is not executable", NormalizeDiagnostic(nonExecutableTarget), StringComparison.Ordinal);

            var validFixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "valid"),
                AppRunFixtureKind.ValidSymlink);
            var valid = RunPowerShell(
                validator,
                [
                    "-PackagePath", validFixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", validFixture.ExpectedManifest,
                    "-OutputPath", Path.Combine(root, "valid-appimage-manifest.json")
                ],
                root);
            Assert.Equal(0, valid.ExitCode);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationWaitsForFlushedInitializationMarker()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "delayed-flush"),
                AppRunFixtureKind.ValidSymlink,
                appRunMarkerFlushDelayMilliseconds: 250);
            var result = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1"),
                [
                    "-PackagePath", fixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", fixture.ExpectedManifest,
                    "-OutputPath", Path.Combine(root, "delayed-flush-manifest.json"),
                    "-LaunchTimeoutSeconds", "5",
                    "-ProcessCleanupTimeoutSeconds", "5"
                ],
                root);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(
                "label=AppRun stage=application-initialization-marker-visible",
                result.StandardOutput,
                StringComparison.Ordinal);
            Assert.Contains(
                "label=AppImage runtime stage=application-initialization-marker-visible",
                result.StandardOutput,
                StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationTimesOutAndReapsBufferedProcess()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var outputPath = Path.Combine(root, "buffered-forever-manifest.json");
            var fixture = CreateLinuxAppImageFixture(
                Path.Combine(root, "buffered-forever"),
                AppRunFixtureKind.ValidSymlink,
                appRunMarkerFlushDelayMilliseconds: -1);
            var result = RunPowerShell(
                Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1"),
                [
                    "-PackagePath", fixture.Package,
                    "-PackageKind", "AppImage",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", fixture.ExpectedManifest,
                    "-OutputPath", outputPath,
                    "-LaunchTimeoutSeconds", "1",
                    "-ProcessCleanupTimeoutSeconds", "5"
                ],
                root);

            Assert.NotEqual(0, result.ExitCode);
            var diagnostic = NormalizeDiagnostic(result);
            Assert.Contains(
                "did not expose the application initialization marker",
                diagnostic,
                StringComparison.Ordinal);
            Assert.Contains(
                "within 1 seconds while the process remained alive",
                diagnostic,
                StringComparison.Ordinal);
            Assert.Contains("stage=application-initialization-timeout", diagnostic, StringComparison.Ordinal);
            Assert.Contains("stage=process-reaped", diagnostic, StringComparison.Ordinal);

            var failureDirectory = Assert.Single(
                Directory.GetDirectories(root, "buffered-forever-manifest.json.failure-*"));
            var standardOutputPath = Assert.Single(
                Directory.GetFiles(failureDirectory, "stdout.txt", SearchOption.AllDirectories));
            var standardErrorPath = Assert.Single(
                Directory.GetFiles(failureDirectory, "stderr.txt", SearchOption.AllDirectories));
            var eventPath = Assert.Single(
                Directory.GetFiles(failureDirectory, "events.jsonl", SearchOption.AllDirectories));
            var processIdPath = Assert.Single(
                Directory.GetFiles(failureDirectory, "fixture.pid", SearchOption.AllDirectories));
            Assert.Contains("fixture-stdout", File.ReadAllText(standardOutputPath), StringComparison.Ordinal);
            Assert.Contains("fixture-stderr", File.ReadAllText(standardErrorPath), StringComparison.Ordinal);
            Assert.Equal(0, new FileInfo(eventPath).Length);

            var processId = int.Parse(File.ReadAllText(processIdPath), System.Globalization.CultureInfo.InvariantCulture);
            Assert.False(IsProcessAlive(processId));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsPackageManagerVersionMismatch()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var validator = Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1");
            var debPackage = CreateLinuxDebPackage(
                root,
                "amd64",
                includeExecuteBits: true,
                version: "1.1.2");
            var debResult = RunPowerShell(
                validator,
                [
                    "-PackagePath", debPackage,
                    "-PackageKind", "deb",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", debPackage + ".expected.json",
                    "-OutputPath", Path.Combine(root, "deb-version-manifest.json")
                ],
                root);
            Assert.NotEqual(0, debResult.ExitCode);
            Assert.Contains($"package version 1.1.2-1 does not match {RepositoryNativeVersion}-1", NormalizeDiagnostic(debResult), StringComparison.Ordinal);

            var rpmPackage = CreateLinuxRpmPackage(root, "x86_64", "1.1.2");
            var rpmResult = RunPowerShell(
                validator,
                [
                    "-PackagePath", rpmPackage,
                    "-PackageKind", "rpm",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", rpmPackage + ".expected.json",
                    "-OutputPath", Path.Combine(root, "rpm-version-manifest.json")
                ],
                root);
            Assert.NotEqual(0, rpmResult.ExitCode);
            Assert.Contains($"package EVR 0:1.1.2-1 does not match 0:{RepositoryNativeVersion}-1", NormalizeDiagnostic(rpmResult), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsRpmEvrMismatch()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var validator = Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1");
            var releasePackage = CreateLinuxRpmPackage(root, "x86_64", RepositoryNativeVersion, release: "2");
            var releaseResult = RunPowerShell(
                validator,
                [
                    "-PackagePath", releasePackage,
                    "-PackageKind", "rpm",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", releasePackage + ".expected.json",
                    "-OutputPath", Path.Combine(root, "rpm-release-manifest.json")
                ],
                root);
            Assert.NotEqual(0, releaseResult.ExitCode);
            Assert.Contains($"package EVR 0:{RepositoryNativeVersion}-2 does not match 0:{RepositoryNativeVersion}-1", NormalizeDiagnostic(releaseResult), StringComparison.Ordinal);

            var epochPackage = CreateLinuxRpmPackage(root, "x86_64", RepositoryNativeVersion, epoch: 1);
            var epochResult = RunPowerShell(
                validator,
                [
                    "-PackagePath", epochPackage,
                    "-PackageKind", "rpm",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", epochPackage + ".expected.json",
                    "-OutputPath", Path.Combine(root, "rpm-epoch-manifest.json")
                ],
                root);
            Assert.NotEqual(0, epochResult.ExitCode);
            Assert.Contains($"package EVR 1:{RepositoryNativeVersion}-1 does not match 0:{RepositoryNativeVersion}-1", NormalizeDiagnostic(epochResult), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "xUnit",
        "xUnit1013:Public method should be marked as test")]
    public static void LinuxReleasePackageValidationRejectsPackageManagerIdentityMismatch()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var validator = Path.Combine(RepositoryRoot, "script", "validate-release-package.ps1");
            var debPackage = CreateLinuxDebPackage(
                root,
                "amd64",
                includeExecuteBits: true,
                packageName: "downkyi-fixture");
            var debResult = RunPowerShell(
                validator,
                [
                    "-PackagePath", debPackage,
                    "-PackageKind", "deb",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", debPackage + ".expected.json",
                    "-OutputPath", Path.Combine(root, "deb-identity-manifest.json")
                ],
                root);
            Assert.NotEqual(0, debResult.ExitCode);
            Assert.Contains("package identity downkyi-fixture does not match downkyi", NormalizeDiagnostic(debResult), StringComparison.Ordinal);

            var rpmPackage = CreateLinuxRpmPackage(root, "x86_64", RepositoryNativeVersion, "downkyi-fixture");
            var rpmResult = RunPowerShell(
                validator,
                [
                    "-PackagePath", rpmPackage,
                    "-PackageKind", "rpm",
                    "-RuntimeIdentifier", "linux-x64",
                    "-ExpectedManifestPath", rpmPackage + ".expected.json",
                    "-OutputPath", Path.Combine(root, "rpm-identity-manifest.json")
                ],
                root);
            Assert.NotEqual(0, rpmResult.ExitCode);
            Assert.Contains("package identity downkyi-fixture does not match downkyi", NormalizeDiagnostic(rpmResult), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static void WriteNonEmptyFile(string path) => File.WriteAllText(path, "fixture");

    private static void WritePeFile(string path, ushort machine)
    {
        var image = new byte[512];
        image[0] = 0x4d;
        image[1] = 0x5a;
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3c), 0x80);
        image[0x80] = 0x50;
        image[0x81] = 0x45;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x84), machine);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x86), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x94), 0xf0);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x96), 0x22);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x98), 0x20b);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0xdc), 3);
        File.WriteAllBytes(path, image);
    }

    private static void WriteElfFile(string path, ushort machine)
    {
        var image = new byte[64];
        image[0] = 0x7f;
        image[1] = 0x45;
        image[2] = 0x4c;
        image[3] = 0x46;
        image[4] = 2;
        image[5] = 1;
        image[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(16), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(18), machine);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(20), 1);
        File.WriteAllBytes(path, image);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static string CreateLinuxDebPackage(
        string root,
        string architecture,
        bool includeExecuteBits,
        bool ownerOnlyExecute = false,
        string? version = null,
        string packageName = "downkyi",
        bool crossFormatExecutable = false,
        bool mixedArchitectureLibrary = false)
    {
        version ??= RepositoryNativeVersion;
        var packageRoot = Path.Combine(root, $"deb-{architecture}-{includeExecuteBits}-{ownerOnlyExecute}-{version}-{packageName}");
        var controlDirectory = Path.Combine(packageRoot, "DEBIAN");
        var runtime = Path.Combine(packageRoot, "usr", "lib", "downkyi");
        Directory.CreateDirectory(controlDirectory);
        Directory.CreateDirectory(Path.Combine(runtime, "ffmpeg"));

        File.Copy(typeof(ReleaseSafetyRegressionTests).Assembly.Location, Path.Combine(runtime, "DownKyi.dll"));
        var executables = new[]
        {
            Path.Combine(runtime, "DownKyi"),
            Path.Combine(runtime, "ffmpeg", "ffmpeg"),
            Path.Combine(runtime, "ffmpeg", "ffprobe")
        };
        foreach (var executable in executables)
        {
            File.Copy("/bin/true", executable);
        }
        if (crossFormatExecutable)
        {
            WritePeFile(executables[0], 0x8664);
        }
        if (mixedArchitectureLibrary)
        {
            WriteElfFile(Path.Combine(runtime, "wrong-architecture-fixture.so"), 0x00b7);
        }

        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        if (includeExecuteBits)
        {
            mode |= UnixFileMode.UserExecute;
            if (!ownerOnlyExecute)
            {
                mode |= UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            }
        }
        foreach (var executable in executables)
        {
            File.SetUnixFileMode(executable, mode);
        }

        File.WriteAllText(Path.Combine(runtime, "DownKyi.deps.json"), "{\"libraries\":{\"Avalonia.Themes.Fluent/fixture\":{}}}");
        WriteNonEmptyFile(Path.Combine(runtime, "Avalonia.Themes.Fluent.dll"));
        File.WriteAllText(
            Path.Combine(controlDirectory, "control"),
            $"Package: {packageName}\nVersion: {version}-1\nArchitecture: {architecture}\nMaintainer: fixture@example.invalid\nDescription: DownKyi release validator fixture\n");

        var package = Path.Combine(root, $"fixture-{architecture}-{includeExecuteBits}-{ownerOnlyExecute}-{version}-{packageName}.deb");
        WriteExpectedManifest(
            runtime,
            architecture == "amd64" ? "linux-x64" : "linux-arm64",
            package + ".expected.json",
            root);
        RunRequired("dpkg-deb", ["--root-owner-group", "--build", packageRoot, package], root);
        return package;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static string CreateLinuxRpmPackage(
        string root,
        string architecture,
        string version,
        string packageName = "downkyi",
        string release = "1",
        int? epoch = null)
    {
        var topDirectory = Path.Combine(root, $"rpm-{architecture}-{version}-{packageName}-{release}-{epoch ?? 0}");
        var runtime = Path.Combine(topDirectory, "payload", "usr", "lib", "downkyi");
        foreach (var directory in new[] { "BUILD", "BUILDROOT", "RPMS", "SOURCES", "SPECS", "SRPMS" })
        {
            Directory.CreateDirectory(Path.Combine(topDirectory, directory));
        }
        Directory.CreateDirectory(Path.Combine(runtime, "ffmpeg"));

        File.Copy(typeof(ReleaseSafetyRegressionTests).Assembly.Location, Path.Combine(runtime, "DownKyi.dll"));
        var executables = new[]
        {
            Path.Combine(runtime, "DownKyi"),
            Path.Combine(runtime, "ffmpeg", "ffmpeg"),
            Path.Combine(runtime, "ffmpeg", "ffprobe")
        };
        foreach (var executable in executables)
        {
            File.Copy("/bin/true", executable);
            File.SetUnixFileMode(
                executable,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        File.WriteAllText(Path.Combine(runtime, "DownKyi.deps.json"), "{\"libraries\":{\"Avalonia.Themes.Fluent/fixture\":{}}}");
        WriteNonEmptyFile(Path.Combine(runtime, "Avalonia.Themes.Fluent.dll"));

        var specPath = Path.Combine(topDirectory, "SPECS", "downkyi-fixture.spec");
        var epochLine = epoch.HasValue ? $"Epoch: {epoch.Value}\n" : string.Empty;
        File.WriteAllText(
            specPath,
            $$"""
            %global _build_id_links none
            Name: {{packageName}}
            {{epochLine}}Version: {{version}}
            Release: {{release}}
            Summary: DownKyi release validator fixture
            License: MIT
            BuildArch: {{architecture}}
            AutoReqProv: no

            %description
            DownKyi release validator fixture.

            %install
            mkdir -p %{buildroot}/usr/lib/downkyi
            cp -a "{{runtime}}/." %{buildroot}/usr/lib/downkyi/

            %files
            /usr/lib/downkyi
            """);
        RunRequired("rpmbuild", ["-bb", "--define", $"_topdir {topDirectory}", specPath], root);
        var package = Directory.GetFiles(Path.Combine(topDirectory, "RPMS", architecture), "*.rpm").Single();
        WriteExpectedManifest(runtime, "linux-x64", package + ".expected.json", root);
        return package;
    }

    private enum AppRunFixtureKind
    {
        Missing,
        RegularExitsImmediately,
        ValidSymlink,
        MissingTarget,
        WrongTarget,
        NonExecutableTarget
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static (string Package, string ExpectedManifest) CreateLinuxAppImageFixture(
        string root,
        AppRunFixtureKind appRunKind,
        bool outerRuntimeStaysRunning = true,
        int appRunMarkerFlushDelayMilliseconds = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(appRunMarkerFlushDelayMilliseconds, -1);

        Directory.CreateDirectory(root);
        var appRoot = Path.Combine(root, "app-root");
        var runtime = Path.Combine(appRoot, "usr", "bin");
        Directory.CreateDirectory(Path.Combine(runtime, "ffmpeg"));

        File.Copy(typeof(ReleaseSafetyRegressionTests).Assembly.Location, Path.Combine(runtime, "DownKyi.dll"));
        var downKyiSource = Path.Combine(root, "downkyi-fixture.c");
        var markerVisibility = appRunMarkerFlushDelayMilliseconds < 0
            ? "for (;;) pause();"
            : $"usleep({appRunMarkerFlushDelayMilliseconds * 1000}); if (fflush(file) != 0) return 6;";
        File.WriteAllText(
            downKyiSource,
            """
            #include <stdio.h>
            #include <stdlib.h>
            #include <sys/stat.h>
            #include <unistd.h>

            static int signal_initialized(void) {
                const char *root = getenv("DOWNKYI_DATA_DIR");
                char logs[4096];
                char day[4096];
                char marker[4096];
                char pid_path[4096];
                if (root == NULL ||
                    snprintf(logs, sizeof(logs), "%s/Logs", root) >= (int)sizeof(logs) ||
                    snprintf(day, sizeof(day), "%s/fixture", logs) >= (int)sizeof(day) ||
                    snprintf(marker, sizeof(marker), "%s/events.jsonl", day) >= (int)sizeof(marker) ||
                    snprintf(pid_path, sizeof(pid_path), "%s/fixture.pid", root) >= (int)sizeof(pid_path)) return 2;
                mkdir(root, 0755);
                mkdir(logs, 0755);
                mkdir(day, 0755);
                FILE *pid_file = fopen(pid_path, "w");
                if (pid_file == NULL) return 3;
                if (fprintf(pid_file, "%d\n", getpid()) < 0 || fclose(pid_file) != 0) return 4;
                fputs("fixture-stdout\n", stdout);
                fflush(stdout);
                fputs("fixture-stderr\n", stderr);
                fflush(stderr);
                FILE *file = fopen(marker, "w");
                if (file == NULL) return 5;
                fputs("{\"message\":\"Application initialized. Fixture\"}\n", file);
                __MARKER_VISIBILITY__
                return fclose(file) == 0 ? 0 : 7;
            }

            int main(void) {
                if (signal_initialized() != 0) return 5;
                for (;;) pause();
            }
            """
            .Replace("__MARKER_VISIBILITY__", markerVisibility, StringComparison.Ordinal));
        RunRequired("gcc", ["-O2", "-o", Path.Combine(runtime, "DownKyi"), downKyiSource], root);
        File.Copy("/bin/true", Path.Combine(runtime, "ffmpeg", "ffmpeg"));
        File.Copy("/bin/true", Path.Combine(runtime, "ffmpeg", "ffprobe"));
        File.WriteAllText(Path.Combine(runtime, "DownKyi.deps.json"), "{\"libraries\":{\"Avalonia.Themes.Fluent/fixture\":{}}}");
        WriteNonEmptyFile(Path.Combine(runtime, "Avalonia.Themes.Fluent.dll"));

        var expectedManifest = Path.Combine(root, "appimage-expected.json");
        WriteExpectedManifest(runtime, "linux-x64", expectedManifest, root);

        var appRun = Path.Combine(appRoot, "AppRun");
        switch (appRunKind)
        {
            case AppRunFixtureKind.RegularExitsImmediately:
                File.WriteAllText(appRun, "#!/bin/sh\nexit 0\n");
                File.SetUnixFileMode(
                    appRun,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                break;
            case AppRunFixtureKind.ValidSymlink:
                File.CreateSymbolicLink(appRun, "usr/bin/DownKyi");
                break;
            case AppRunFixtureKind.MissingTarget:
                File.Delete(Path.Combine(runtime, "DownKyi"));
                File.CreateSymbolicLink(appRun, "usr/bin/DownKyi");
                break;
            case AppRunFixtureKind.WrongTarget:
                File.CreateSymbolicLink(appRun, "usr/bin/OtherApp");
                break;
            case AppRunFixtureKind.NonExecutableTarget:
                File.SetUnixFileMode(
                    Path.Combine(runtime, "DownKyi"),
                    UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                File.CreateSymbolicLink(appRun, "usr/bin/DownKyi");
                break;
            case AppRunFixtureKind.Missing:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(appRunKind));
        }

        var escapedAppRoot = appRoot.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        var outerBehavior = outerRuntimeStaysRunning
            ? "if (signal_initialized() != 0) return 5; for (;;) pause();"
            : "return 0;";
        var runtimeSource = """
            #include <stdio.h>
            #include <stdlib.h>
            #include <string.h>
            #include <sys/stat.h>
            #include <unistd.h>

            static int signal_initialized(void) {
                const char *root = getenv("DOWNKYI_DATA_DIR");
                char logs[4096];
                char day[4096];
                char marker[4096];
                if (root == NULL ||
                    snprintf(logs, sizeof(logs), "%s/Logs", root) >= (int)sizeof(logs) ||
                    snprintf(day, sizeof(day), "%s/fixture", logs) >= (int)sizeof(day) ||
                    snprintf(marker, sizeof(marker), "%s/events.jsonl", day) >= (int)sizeof(marker)) return 2;
                mkdir(root, 0755);
                mkdir(logs, 0755);
                mkdir(day, 0755);
                FILE *file = fopen(marker, "w");
                if (file == NULL) return 3;
                fputs("{\"message\":\"Application initialized. Fixture\"}\n", file);
                return fclose(file) == 0 ? 0 : 4;
            }

            int main(int argc, char **argv) {
                if (argc > 1 && strcmp(argv[1], "--appimage-extract") == 0) {
                    if (mkdir("squashfs-root", 0755) != 0) return 2;
                    char command[8192];
                    int length = snprintf(command, sizeof(command), "cp -a -- \"%s/.\" squashfs-root/", "__APP_ROOT__");
                    if (length < 0 || length >= (int)sizeof(command)) return 3;
                    return system(command) == 0 ? 0 : 4;
                }
                if (argc > 1 && strcmp(argv[1], "--appimage-extract-and-run") == 0) {
                    __OUTER_BEHAVIOR__
                }
                return 1;
            }
            """
            .Replace("__APP_ROOT__", escapedAppRoot, StringComparison.Ordinal)
            .Replace("__OUTER_BEHAVIOR__", outerBehavior, StringComparison.Ordinal);
        var runtimeSourcePath = Path.Combine(root, "appimage-runtime-fixture.c");
        File.WriteAllText(runtimeSourcePath, runtimeSource);
        var package = Path.Combine(root, appRunKind == AppRunFixtureKind.Missing ? "missing-app-run.AppImage" : "fixture.AppImage");
        RunRequired("gcc", ["-O2", "-o", package, runtimeSourcePath], root);
        using (var stream = File.Open(package, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.Position = 8;
            stream.Write([0x41, 0x49, 0x02]);
        }
        File.SetUnixFileMode(
            package,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return (package, expectedManifest);
    }

    private static void WriteExpectedManifest(
        string runtime,
        string runtimeIdentifier,
        string outputPath,
        string workingDirectory)
    {
        var result = RunPowerShell(
            Path.Combine(RepositoryRoot, "script", "validate-publish-output.ps1"),
            [
                "-PublishDirectory", runtime,
                "-RuntimeIdentifier", runtimeIdentifier,
                "-ExpectedVersion", RepositoryVersion,
                "-OutputPath", outputPath
            ],
            workingDirectory);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Failed to create expected publish manifest: {NormalizeDiagnostic(result)}");
        }
    }

    private static (string Name, string RuntimeIdentifier, string Manifest)[] WriteBuildArtifactInventoryFixture(
        string artifactDirectory)
    {
        var packages = ReleasePackageCatalogTestSupport.LoadPackages(RepositoryVersion)
            .Select(package => (
                Name: package.PackageName,
                package.RuntimeIdentifier,
                Manifest: package.ManifestName))
            .ToArray();

        foreach (var package in packages)
        {
            var packagePath = Path.Combine(artifactDirectory, package.Name);
            File.WriteAllText(packagePath, $"downloaded fixture for {package.Name}");
            if (!OperatingSystem.IsWindows() && package.Name.EndsWith(".AppImage", StringComparison.Ordinal))
            {
                File.SetUnixFileMode(
                    packagePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            var hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(packagePath)));
            File.WriteAllText($"{packagePath}.sha256", $"{hash}  {package.Name}\n");
            File.WriteAllText(
                Path.Combine(artifactDirectory, package.Manifest),
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    runtimeIdentifier = package.RuntimeIdentifier,
                    applicationVersion = RepositoryVersion,
                    files = new[] { new { path = "fixture.bin", bytes = 1, sha256 = new string('0', 64) } }
                }));
        }

        return packages;
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void AssertArm64PromotionContract(string workflow)
    {
        var buildLinux = GetWorkflowJob(workflow, "build-linux");
        var validateArm64 = GetWorkflowJob(workflow, "validate-linux-arm64");
        var preRelease = GetWorkflowJob(workflow, "pre-release-validation");
        var release = GetWorkflowJob(workflow, "release");

        Assert.Contains(
            "name: linux-arm64-${{ matrix.kind }}-candidate",
            buildLinux,
            StringComparison.Ordinal);
        Assert.Contains(
            "path: linux-arm64-${{ matrix.kind }}.candidate.internal.transport.tar",
            buildLinux,
            StringComparison.Ordinal);
        Assert.Contains("if: ${{ matrix.kind != 'AppImage' && matrix.cpu == 'x64' }}", buildLinux, StringComparison.Ordinal);
        Assert.Contains("if: ${{ matrix.kind == 'AppImage' && matrix.cpu == 'x64' }}", buildLinux, StringComparison.Ordinal);
        Assert.Contains("build-linux", JobDependencies(validateArm64));
        Assert.Contains("name: linux-arm64-${{ matrix.kind }}-candidate", validateArm64, StringComparison.Ordinal);
        Assert.Contains("if: ${{ failure() }}", validateArm64, StringComparison.Ordinal);
        Assert.Contains(
            "name: linux-arm64-${{ matrix.kind }}-validation-diagnostics",
            validateArm64,
            StringComparison.Ordinal);
        Assert.Contains("path: candidate/*.failure-*", validateArm64, StringComparison.Ordinal);
        Assert.Contains("name: ${{ matrix.artifact }}", validateArm64, StringComparison.Ordinal);
        Assert.Contains("path: ${{ matrix.transport }}", validateArm64, StringComparison.Ordinal);
        Assert.Contains("candidate/${{ matrix.name }}.sha256", validateArm64, StringComparison.Ordinal);
        Assert.Contains("validate-linux-arm64", JobDependencies(preRelease));
        Assert.Contains("pre-release-validation", JobDependencies(release));
        Assert.Contains(
            "./script/validate-build-run-artifacts.ps1",
            release,
            StringComparison.Ordinal);
        Assert.Contains(
            "-Scope Inventory",
            release,
            StringComparison.Ordinal);
    }

    private static string[] JobDependencies(string job)
    {
        var needs = Assert.Single(job.Split('\n'), line => line.StartsWith("    needs: ", StringComparison.Ordinal));
        return needs["    needs: ".Length..].Trim('[', ']').Split(',', StringSplitOptions.TrimEntries);
    }

    private static string GetWorkflowJob(string workflow, string jobName)
    {
        var normalized = workflow.Replace("\r\n", "\n", StringComparison.Ordinal);
        var marker = $"\n  {jobName}:\n";
        var start = normalized.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Workflow job was not found: {jobName}");
        start += 1;
        var remainder = normalized[(start + marker.Length - 1)..];
        var nextJob = System.Text.RegularExpressions.Regex.Match(
            remainder,
            @"\n  [A-Za-z0-9_-]+:\n",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return nextJob.Success
            ? normalized[start..(start + marker.Length - 1 + nextJob.Index)]
            : normalized[start..];
    }

    private static string NormalizeDiagnostic(ProcessResult result) =>
        System.Text.RegularExpressions.Regex.Replace(
            $"{result.StandardOutput}\n{result.StandardError}",
            @"\s+",
            " ");

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"downkyi-release-gate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }
        Directory.Delete(path, recursive: true);
    }

    private static ProcessResult RunPowerShell(
        string script,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var allArguments = new List<string> { "-NoLogo", "-NoProfile", "-File", script };
        allArguments.AddRange(arguments);
        return RunProcess("pwsh", allArguments, workingDirectory, environment);
    }

    private static ProcessResult RunRequired(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory)
    {
        var result = RunProcess(executable, arguments, workingDirectory);
        Assert.True(result.ExitCode == 0, $"{executable} failed: {result.StandardError}");
        return result;
    }

    private static ProcessResult RunProcess(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var name in new[] { "GITHUB_REF", "MACOS_CERTIFICATE", "MACOS_CERTIFICATE_PWD", "APPLE_ID", "TEAM_ID", "APP_SPECIFIC_PASSWORD" })
        {
            startInfo.Environment.Remove(name);
        }
        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return new ProcessResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "version.txt")) &&
                Directory.Exists(Path.Combine(current.FullName, ".github")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
