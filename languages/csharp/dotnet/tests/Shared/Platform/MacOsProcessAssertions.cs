using System.Globalization;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Core.TestSupport;

internal static class MacOsProcessAssertions
{
    // Check the live Launch Services record for this PID. Reading argv or
    // matching a log entry misses regressions in Activity Monitor.
    internal static void BackgroundName(int pid, string name)
    {
        var result = CapturedProcessRunner.Run("/usr/bin/lsappinfo",
            ["find", "-pid", pid.ToString(CultureInfo.InvariantCulture), "-name", name, "-background"],
            null, TimeSpan.FromSeconds(5));
        Assert.Equal(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.StandardOutput), $"Missing background process '{name}' (PID {pid}).");
    }
}
