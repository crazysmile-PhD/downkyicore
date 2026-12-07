using System.Diagnostics;
using System.Runtime.Versioning;

namespace DownKyi.MacOS.Tests;

[SupportedOSPlatform("macos")]
public sealed class MacReleasePackageValidationTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    [Theory]
    [InlineData("1.1.3", "1.1.3")]
    [InlineData("1.11.2-beta.1", "1.11.2")]
    public void BundleMetadataUsesReleaseVersion(string version, string bundleVersion)
    {
        var root = CreateTemporaryDirectory();
        var plist = Path.Combine(root, "Info.plist");
        try
        {
            File.Copy(Path.Combine(RepositoryRoot, "script", "macos", "Info.plist"), plist);
            var result = Run(
                "/bin/bash",
                [Path.Combine(RepositoryRoot, "script", "macos", "set-bundle-version.sh"), plist, version],
                root);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(bundleVersion, ReadPlistValue(plist, "CFBundleShortVersionString"));
            Assert.Equal(bundleVersion, ReadPlistValue(plist, "CFBundleVersion"));
            Assert.Equal("15.0", ReadPlistValue(plist, "LSMinimumSystemVersion"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RuntimeArchitectureValidatorRejectsOppositeMachO()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            const string actualRid = "osx-x64";
            const string oppositeRid = "osx-arm64";
            var app = CreateRuntimeFixture(root);
            var validator = Path.Combine(RepositoryRoot, "script", "macos", "verify-runtime-architecture.sh");

            Assert.Equal(0, Run("/bin/bash", [validator, app, actualRid], root).ExitCode);
            var mismatch = Run("/bin/bash", [validator, app, oppositeRid], root);
            Assert.NotEqual(0, mismatch.ExitCode);
            Assert.Contains("expected", mismatch.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("libvlc.dylib")]
    [InlineData("libvlccore.dylib")]
    public void RuntimeArchitectureValidatorRejectsMissingOrWrongArchitectureVlcLibrary(string libraryName)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var app = CreateRuntimeFixture(root);
            var library = Path.Combine(app, "Contents", "MacOS", "libvlc", "osx-x64", "lib", libraryName);
            var validator = Path.Combine(RepositoryRoot, "script", "macos", "verify-runtime-architecture.sh");
            CreateFixtureNativeLibrary(root, library, "arm64");
            var mismatch = Run("/bin/bash", [validator, app, "osx-x64"], root);
            Assert.NotEqual(0, mismatch.ExitCode);
            Assert.Contains(libraryName, mismatch.StandardError, StringComparison.Ordinal);
            Assert.Contains("expected 'x86_64'", mismatch.StandardError, StringComparison.Ordinal);

            File.Delete(library);
            var missing = Run("/bin/bash", [validator, app, "osx-x64"], root);
            Assert.NotEqual(0, missing.ExitCode);
            Assert.Contains(libraryName, missing.StandardError, StringComparison.Ordinal);
            Assert.Contains("missing", missing.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateRuntimeFixture(string root)
    {
        const string architecture = "x86_64";
        var app = Path.Combine(root, "Fixture.app");
        var runtime = Path.Combine(app, "Contents", "MacOS");
        var sourceBinary = "/usr/bin/true";
        var architectures = Run("/usr/bin/lipo", ["-archs", sourceBinary], root)
            .StandardOutput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(architecture, architectures);
        foreach (var relativePath in new[] { "DownKyi", "ffmpeg/ffmpeg", "ffmpeg/ffprobe" })
        {
            var path = Path.Combine(runtime, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (architectures.Length == 1)
                File.Copy(sourceBinary, path);
            else
                Assert.Equal(0, Run("/usr/bin/lipo", [sourceBinary, "-thin", architecture, "-output", path], root).ExitCode);
        }
        foreach (var libraryName in new[] { "libvlc.dylib", "libvlccore.dylib" })
            CreateFixtureNativeLibrary(root, Path.Combine(runtime, "libvlc", "osx-x64", "lib", libraryName), architecture);
        return app;
    }

    private static void CreateFixtureNativeLibrary(string root, string destination, string architecture)
    {
        var source = Path.Combine(root, "libvlc-fixture.c");
        File.WriteAllText(source, "int libvlc_fixture(void) { return 1; }\n");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination)) File.Delete(destination);
        var result = Run("/usr/bin/clang",
            ["-arch", architecture, "-dynamiclib", source, $"-Wl,-install_name,@rpath/{Path.GetFileName(destination)}", "-o", destination], root);
        Assert.True(result.ExitCode == 0, result.StandardError);
    }

    [Fact]
    public void DmgPackageCoordinatorOwnsVersionAndArtifactBoundaryChecks()
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "script",
            "macos",
            "validate-dmg-package.sh"));

        Assert.Contains("CFBundleShortVersionString", script, StringComparison.Ordinal);
        Assert.Contains("CFBundleVersion", script, StringComparison.Ordinal);
        Assert.Contains("verify-runtime-architecture.sh", script, StringComparison.Ordinal);
        Assert.Contains("validate_app_boundary", script, StringComparison.Ordinal);
        Assert.Contains("mounted DMG", script, StringComparison.Ordinal);
        Assert.Contains("installed copy", script, StringComparison.Ordinal);
    }

    private static string ReadPlistValue(string plist, string key) =>
        Run("/usr/libexec/PlistBuddy", ["-c", $"Print :{key}", plist], Path.GetDirectoryName(plist)!)
            .StandardOutput.Trim();

    private static ProcessResult Run(string executable, string[] arguments, string workingDirectory)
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

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Failed to start {executable}.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return new ProcessResult(process.ExitCode, output, error);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"downkyi-mac-release-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "DownKyi.sln")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
