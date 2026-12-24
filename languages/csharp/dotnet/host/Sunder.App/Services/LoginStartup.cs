using System.Runtime.Versioning;
using System.Xml.Linq;

namespace Sunder.App.Services;

internal enum LoginMode { Disabled, Background, Window }

// The per-user registration is the setting. Do not recreate a removed entry on
// launch, store credentials in it, or point it at a versioned Host deployment.
internal sealed class LoginStartup(Func<string?> read, Action<string?> write, Func<string, string> format)
{
    internal const string BackgroundArgument = "--background";
    internal const string WindowArgument = "--open-at-login";
    private const string Label = "com.younics.sunder.login";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Sunder";

    internal static LoginStartup ForCurrentUser()
    {
        var executable = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("APPIMAGE") is { } image
            && Path.IsPathFullyQualified(image) && File.Exists(image) ? image : Environment.ProcessPath;
        if (executable is null || !Path.IsPathFullyQualified(executable) || executable.Any(char.IsControl)
            || string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Open the installed Sunder application to configure login.");

        if (OperatingSystem.IsWindows())
            return new(ReadRunValue, WriteRunValue, argument => WindowsCommand(executable, argument));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(home)) throw new InvalidOperationException("The home folder is unavailable.");
        if (OperatingSystem.IsMacOS())
            return FileEntry(Path.Combine(home, "Library", "LaunchAgents", Label + ".plist"),
                argument => LaunchAgent(executable, argument));
        if (OperatingSystem.IsLinux())
        {
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(config) || !Path.IsPathFullyQualified(config)) config = Path.Combine(home, ".config");
            return FileEntry(Path.Combine(config, "autostart", Label + ".desktop"),
                argument => DesktopEntry(executable, argument));
        }
        throw new PlatformNotSupportedException("Login startup is unavailable on this platform.");
    }

    internal LoginMode Read()
    {
        var entry = read();
        if (entry is null) return LoginMode.Disabled;
        if (entry == format(BackgroundArgument)) return LoginMode.Background;
        if (entry == format(WindowArgument)) return LoginMode.Window;
        throw new InvalidOperationException("A different Sunder login entry already exists. Check your system login settings.");
    }

    internal void Save(LoginMode mode)
    {
        if (Read() == mode) return;
        write(mode switch
        {
            LoginMode.Disabled => null,
            LoginMode.Background => format(BackgroundArgument),
            LoginMode.Window => format(WindowArgument),
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        });
    }

    internal static LoginStartup FileEntry(string path, Func<string, string> format)
    {
        string? ReadEntry()
        {
            var file = new FileInfo(path);
            if (file.LinkTarget is not null || file.Exists && file.Length > 64 * 1024)
                throw new IOException("The Sunder login entry is not a regular settings file.");
            return file.Exists ? File.ReadAllText(path) : null;
        }

        void WriteEntry(string? entry)
        {
            if (entry is null)
            {
                File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream)) writer.Write(entry);
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }

        return new(ReadEntry, WriteEntry, format);
    }

    internal static string LaunchAgent(string executable, string argument) =>
        new XElement("plist", new XAttribute("version", "1.0"),
            new XElement("dict",
                new XElement("key", "Label"), new XElement("string", Label),
                new XElement("key", "ProgramArguments"),
                new XElement("array", new XElement("string", executable), new XElement("string", argument)),
                new XElement("key", "LimitLoadToSessionType"), new XElement("string", "Aqua"),
                new XElement("key", "RunAtLoad"), new XElement("true"))).ToString();

    internal static string DesktopEntry(string executable, string argument)
    {
        // Desktop Entry applies string escaping before Exec quoting and field expansion.
        var escaped = executable.Replace("\\", @"\\\\").Replace("\"", "\\\\\"")
            .Replace("`", @"\\`").Replace("$", @"\\$").Replace("%", "%%");
        return $"""
            [Desktop Entry]
            Type=Application
            Name=Sunder
            Exec="{escaped}" {argument}
            Terminal=false
            """;
    }

    internal static string WindowsCommand(string executable, string argument)
    {
        var command = $"\"{executable}\" {argument}";
        return command.Length <= 260 ? command
            : throw new InvalidOperationException("The installed path is too long for Windows login startup.");
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadRunValue()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) switch
        {
            null => null,
            string entry => entry,
            _ => throw new InvalidOperationException("The Windows Sunder login entry has an unexpected type."),
        };
    }

    [SupportedOSPlatform("windows")]
    private static void WriteRunValue(string? command)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (command is null) key.DeleteValue(RunValue, throwOnMissingValue: false);
        else key.SetValue(RunValue, command);
    }
}
