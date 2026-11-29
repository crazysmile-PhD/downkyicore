using System.Runtime.CompilerServices;
using Xunit.v3;

namespace DownKyi.Desktop.Tests;

[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer(typeof(AvaloniaFactDiscoverer))]
internal sealed class AvaloniaFactAttribute(
    [CallerFilePath] string? sourceFilePath = null,
    [CallerLineNumber] int sourceLineNumber = -1)
    : FactAttribute(sourceFilePath, sourceLineNumber);
