using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static partial class StartupHook
{
    private const string FixtureValue = "downkyi-native-fixture%2Fvalue";
    private const string ExpectedHeader = "SESSDATA=" + FixtureValue;

    public static void Initialize()
    {
        var mode = Environment.GetEnvironmentVariable("DOWNKYI_CREDENTIAL_PROBE") ?? "missing";
        try
        {
            if (OperatingSystem.IsMacOS() && NativeMethods.SetUserInteractionAllowed(0) != 0)
                throw new InvalidOperationException("Could not disable interactive keychain prompts.");
            Execute(mode);
            Console.WriteLine(JsonSerializer.Serialize(new { mode, passed = true }));
            Environment.Exit(0);
        }
        catch (Exception exception) when (exception is TargetInvocationException or InvalidOperationException
            or IOException or TypeLoadException or MissingMemberException or ArgumentException)
        {
            var cause = exception is TargetInvocationException invocation ? invocation.InnerException ?? exception : exception;
            Console.WriteLine(JsonSerializer.Serialize(new { mode, passed = false, error = cause.GetType().FullName }));
            Environment.Exit(1);
        }
    }

    private static void Execute(string mode)
    {
        var root = Environment.GetEnvironmentVariable("DOWNKYI_DATA_DIR")
            ?? throw new InvalidOperationException("An isolated data directory is required.");
        var config = Path.Combine(root, "Config");
        Directory.CreateDirectory(config);
        var loginPath = Path.Combine(config, "Login");
        var assembly = Assembly.Load("DownKyi.Infrastructure");
        var loginType = assembly.GetType("DownKyi.Infrastructure.Bilibili.LoginHelper", throwOnError: true)!;
        var cookieType = assembly.GetType("DownKyi.Infrastructure.Storage.DownKyiCookie", throwOnError: true)!;
        var isLegacy = loginType.IsAbstract && loginType.IsSealed;
        object? login = null;
        if (!isLegacy)
        {
            var logging = Assembly.Load("Microsoft.Extensions.Logging.Abstractions");
            var logger = logging.GetType("Microsoft.Extensions.Logging.Abstractions.NullLogger`1", throwOnError: true)!
                .MakeGenericType(loginType).GetField("Instance")!.GetValue(null)!;
            login = Activator.CreateInstance(loginType, logger);
        }
        using var lifetime = login as IDisposable;
        var cookies = Array.CreateInstance(cookieType, 1);
        cookies.SetValue(Activator.CreateInstance(cookieType, "SESSDATA", FixtureValue, ".bilibili.com", true), 0);
        var save = loginType.GetMethods().Single(method => method.Name == "SaveLoginInfoCookies"
            && method.GetParameters()[0].ParameterType.IsGenericType);
        object? Save() => save.Invoke(login, save.GetParameters().Length == 1 ? [cookies] : [cookies, CancellationToken.None]);
        object? Read() => loginType.GetMethod("GetLoginInfoCookiesString")!.Invoke(login, null);
        object? Delete() => loginType.GetMethod("DeleteLoginInfoCookies")!.Invoke(login, null);

        switch (mode)
        {
            case "legacy-seed":
                Require(isLegacy && Equals(Save(), true), "Legacy save failed.");
                Require(File.Exists(loginPath), "Legacy source missing.");
                break;
            case "seed":
                Require(!isLegacy && Equals(Save(), true), "Secure save failed.");
                Require(Equals(Read(), ExpectedHeader), "Secure read-back failed.");
                AssertNoPlaintext(config);
                break;
            case "read":
                Require(!isLegacy && Equals(Read(), ExpectedHeader), "Secure reopen or migration failed.");
                Require(!File.Exists(loginPath), "Legacy source was not cleaned.");
                AssertNoPlaintext(config);
                break;
            case "unavailable":
                Require(!isLegacy && Equals(Read(), string.Empty), "Unavailable vault returned credentials.");
                var status = loginType.GetProperty("PersistenceStatus")!.GetValue(login)!.ToString();
                Require(status is "Unavailable" or "ReauthenticationRequired", "Unavailable vault was not classified.");
                Require(Equals(Save(), false), "Unavailable vault unexpectedly saved.");
                AssertNoPlaintext(config);
                break;
            case "delete":
                Require(!isLegacy && Equals(Delete(), true), "Secure deletion failed.");
                break;
            default:
                throw new InvalidOperationException("Unknown probe mode.");
        }
    }

    private static void AssertNoPlaintext(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            Require(!File.ReadAllText(path).Contains(FixtureValue, StringComparison.Ordinal), "Plaintext credential found.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static partial class NativeMethods
    {
        [LibraryImport("/System/Library/Frameworks/Security.framework/Security", EntryPoint = "SecKeychainSetUserInteractionAllowed")]
        internal static partial int SetUserInteractionAllowed(byte allowed);
    }
}
