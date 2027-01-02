using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;

namespace Sunder.Native.Package;

internal static class Tool
{
    private const string Help = """
        sunder-native — build a standalone Sunder Worker and portable view

        new <directory> --language rust|c|cpp --package-id <id> --package-name <name>
                        [--service-language rust|c|cpp] [--no-ui]
        generate [--project <directory>]
        build | test | pack [--project <directory>] [--locked]

        Use --json for machine-readable results. Only build or test projects you trust:
        compiler inputs can execute code and test runs the Worker under your account.
        Set SUNDER_SDK to the extracted CMake SDK for a C or C++ Worker.
        """;
    internal const string RustCrate = "sunder-sdk";
    internal static readonly string Version = typeof(Tool).Assembly.GetName().Version!.ToString(3);
    internal static readonly string Rid = RuntimeInformation.RuntimeIdentifier;
    internal static string Sdk(string language) => typeof(Tool).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == (language == "rust" ? "RustSdk" : "CMakeSdk")).Value!;
    internal static string Extension(string language) => language switch
    {
        "rust" => "rs", "c" => "c", "cpp" => "cpp",
        _ => throw new ArgumentException("Choose rust, c or cpp."),
    };

    internal static byte[] Resource(string name)
    {
        using var resource = typeof(Tool).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing embedded '{name}'. Use a complete sunder-native distribution.");
        using var bytes = new MemoryStream();
        resource.CopyTo(bytes);
        return bytes.ToArray();
    }

    internal static string Template(string name) => Encoding.UTF8.GetString(Resource("starter/" + name));

    private static async Task<int> Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is [] or ["--help"] or ["-h"]) { Console.WriteLine(Help); return 0; }
        if (args is ["--version"]) { Console.WriteLine(Version); return 0; }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            if (!SunderPackageFormat.IsRuntimeIdentifier(Rid))
                throw new PlatformNotSupportedException($"Unsupported Host platform '{Rid}'.");
            var command = args[0];
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            var start = command == "new" ? 2 : 1;
            for (var index = start; index < args.Length; index++)
            {
                var key = args[index];
                var choice = key == "--json" || (command == "new" ? key == "--no-ui" : key == "--locked" && command != "generate");
                if (!choice && (command == "new"
                        ? key is not ("--language" or "--service-language" or "--package-id" or "--package-name")
                        : key != "--project"))
                    throw new ArgumentException($"Unknown argument '{key}'. See --help.");
                if (!choice && (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]) ||
                                args[index].StartsWith("--", StringComparison.Ordinal)))
                    throw new ArgumentException($"Missing value for {key}.");
                if (!options.TryAdd(key, choice ? "" : args[index])) throw new ArgumentException($"Repeated argument '{key}'.");
            }
            string Required(string key) => options.GetValueOrDefault(key) ?? throw new ArgumentException($"Specify {key}.");
            var json = options.ContainsKey("--json");
            if (command == "new")
            {
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("Specify a new project directory.");
                var root = GeneratedOutputPathSafety.NormalizeTrustedSystemAliases(args[1]);
                var language = Required("--language");
                var worker = options.GetValueOrDefault("--service-language", language);
                var ui = !options.ContainsKey("--no-ui");
                if (!ui && language != worker) throw new ArgumentException("Use --language for a Worker without a view.");
                var project = Starter.Create(root, Required("--package-id"), Required("--package-name"), worker, ui ? language : null);
                Console.WriteLine(json ? Json.Pretty(project) : $"Created {project.Name} at {root}\nRun sunder-native test in the project directory.");
                return 0;
            }
            if (command is not ("generate" or "build" or "test" or "pack")) throw new ArgumentException(Help);
            var directory = GeneratedOutputPathSafety.NormalizeTrustedSystemAliases(options.GetValueOrDefault("--project", "."));
            var result = await Builder.RunAsync(directory, command, options.ContainsKey("--locked"), stop.Token);
            Console.WriteLine(json ? Json.Pretty(result) : result.ToString());
            return 0;
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException or FormatException or
                  ArgumentException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException or
                  System.ComponentModel.Win32Exception or TimeoutException or AggregateException)
        {
            Console.Error.WriteLine($"sunder-native: {error.Message}");
            return 1;
        }
    }
}
