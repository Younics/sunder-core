using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using static Sunder.Package.Build.Tasks.GeneratedOutputPathSafety;

namespace Sunder.Native.Package;

internal sealed record Images(byte[] Worker, byte[]? View);

internal sealed class Compiler(NativeProject project, CancellationToken token)
{
    private const string Wasm = "wasm32-unknown-unknown";
    private readonly string _cargo = project.File("build/cargo");
    private readonly string _cmake = project.File("build/cmake");
    private string? _sdk;
    private string? _rustHost;
    private string? _rustFlags;
    private string? _lockHash;

    private string LockHash() => Json.Hash(Builder.Read(project.File("Cargo.lock"), 32 << 20));
    internal bool LockUnchanged() => !project.Package.UsesRust || _lockHash == LockHash();

    internal async Task PrepareAsync(bool locked)
    {
        if (project.Package.Worker != "rust")
        {
            var sdk = Environment.GetEnvironmentVariable("SUNDER_SDK");
            if (string.IsNullOrWhiteSpace(sdk))
                throw new InvalidDataException($"Set SUNDER_SDK to the extracted Sunder {Tool.Sdk("c")} SDK for {Tool.Rid}.");
            _sdk = NormalizeTrustedSystemAliases(sdk);
            EnsureRegularFile(Path.Combine(_sdk, "lib/cmake/Sunder/SunderConfig.cmake"), "Sunder CMake SDK");
            EnsureSafeAncestors(_cmake, true, "CMake output");
        }
        if (!project.Package.UsesRust) return;
        EnsureSafeAncestors(_cargo, true, "Cargo output");
        EnsureRegularFile(project.File("Cargo.toml"), "Cargo manifest");
        if (!PathExists(project.File("Cargo.lock")))
        {
            if (locked) throw new InvalidDataException("Missing Cargo.lock. Run sunder-native build once and review the lock.");
            await RunAsync("cargo", ["generate-lockfile"]);
        }
        _lockHash = LockHash();
        var compiler = await RunAsync("rustc", ["-vV"], capture: true);
        _rustHost = compiler.Split('\n').SingleOrDefault(line => line.StartsWith("host: ", StringComparison.Ordinal))?[6..].Trim();
        if (string.IsNullOrWhiteSpace(_rustHost)) throw new InvalidDataException("Cannot determine rustc host target.");

        // Verify the exact Cargo selection, including source replacements. Map
        // third-party panic/file! locations so they cannot reveal a home path.
        using var metadata = JsonDocument.Parse(await RunAsync("cargo", ["metadata", "--locked", "--format-version", "1"], capture: true));
        var packages = metadata.RootElement.GetProperty("packages").EnumerateArray().ToArray();
        var selected = packages.Where(p => p.GetProperty("name").GetString() == Tool.RustCrate).ToArray();
        if (selected.Length != 1 || selected[0].GetProperty("version").GetString() != Tool.Sdk("rust") ||
            selected[0].GetProperty("source").GetString() != "registry+https://github.com/rust-lang/crates.io-index")
            throw new InvalidDataException($"Expected {Tool.RustCrate} {Tool.Sdk("rust")} from crates.io in Cargo.lock.");

        var flags = new List<string>();
        if (Environment.GetEnvironmentVariable("CARGO_ENCODED_RUSTFLAGS") is { } encoded)
            flags.AddRange(encoded.Split('\u001f', StringSplitOptions.RemoveEmptyEntries));
        else if (Environment.GetEnvironmentVariable("RUSTFLAGS") is { } raw)
            flags.AddRange(raw.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        flags.Add($"--remap-path-prefix={project.Root}=/package");
        foreach (var package in packages)
        {
            var path = Path.GetDirectoryName(package.GetProperty("manifest_path").GetString()!)!;
            if (PathsEqual(path, project.Root)) continue;
            flags.Add($"--remap-path-prefix={path}=/dependencies/{package.GetProperty("name").GetString()}");
        }
        _rustFlags = string.Join('\u001f', flags);
    }

    internal async Task<Images> CompileAsync()
    {
        string worker;
        var file = Path.GetFileName(NativeWorkerProfile.EntryPoint(Tool.Rid));
        if (project.Package.Worker == "rust")
        {
            await RunAsync("cargo", ["build", "--bin", "worker", "--release", "--locked", "--target-dir", _cargo,
                "--target", _rustHost!], rust: true);
            worker = Path.Combine(_cargo, _rustHost!, "release", file);
        }
        else
        {
            await RunAsync("cmake", ["--fresh", "-S", ".", "-B", _cmake, "-G", "Ninja", "-DCMAKE_BUILD_TYPE=Release",
                $"-DSunder_DIR={Path.Combine(_sdk!, "lib/cmake/Sunder")}"]);
            await RunAsync("cmake", ["--build", _cmake, "--target", "worker"]);
            worker = Path.Combine(_cmake, file);
        }
        var executable = Builder.Read(worker, NativeWorkerProfile.MaximumImageBytes);
        using (var stream = new MemoryStream(executable, writable: false))
            NativeWorkerProfile.ValidateExecutable(stream, Tool.Rid);
        if (project.Package.Ui is not { } ui) return new(executable, null);

        string view;
        if (ui.Language == "rust")
        {
            await RunAsync("cargo", ["rustc", "--lib", "--release", "--locked", "--target-dir", _cargo, "--target", Wasm,
                "--", "-Clink-arg=-zstack-size=32768", "-Clink-arg=--initial-memory=131072",
                "-Clink-arg=--max-memory=131072"], rust: true, wasm: true);
            view = Path.Combine(_cargo, Wasm, "release", "panel.wasm");
        }
        else
        {
            var cpp = ui.Language == "cpp";
            var compiler = Environment.GetEnvironmentVariable(cpp ? "SUNDER_WASM_CXX" : "SUNDER_WASM_CC")
                ?? (cpp ? "clang++" : "clang");
            view = project.File("build/panel.wasm");
            EnsureSafeAncestors(view, true, "Wasm output");
            await RunAsync(compiler, [$"--target={Wasm}", cpp ? "-std=c++20" : "-std=c17", "-Os", "-ffreestanding",
                "-nostdlib", "-fno-exceptions", "-fno-rtti", "-Wall", "-Wextra",
                $"-ffile-prefix-map={project.Root}=/package",
                "-I", "build/generated", "build/generated/" + project.ViewEntry, "src/views/main." + ui.Language,
                "-Wl,--no-entry,--export-memory,--strip-all,-z,stack-size=32768,--initial-memory=131072,--max-memory=131072",
                "-o", view]);
        }
        return new(executable, Builder.Read(view, (int)SunderPackageFormat.MaxBrowserFileBytes));
    }

    private async Task<string> RunAsync(string program, string[] arguments, bool capture = false, bool rust = false, bool wasm = false)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(program)
        {
            WorkingDirectory = project.Root, UseShellExecute = false, RedirectStandardOutput = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (rust)
        {
            var flags = _rustFlags!;
            if (!wasm && OperatingSystem.IsWindows())
            {
                // A wall-clock PE timestamp would invalidate native approval
                // after a clean rebuild of otherwise identical sources.
                flags += _rustHost!.EndsWith("-msvc", StringComparison.Ordinal)
                    ? "\u001f-Ctarget-feature=+crt-static\u001f-Clink-arg=/Brepro"
                    : "\u001f-Clink-arg=-Wl,--no-insert-timestamp";
            }
            else if (!wasm && OperatingSystem.IsMacOS())
            {
                // Even with -reproducible, Apple ld can vary LC_UUID between
                // clean links. Omit it on stripped release Workers, before
                // the linker signs the image. Never patch a signed binary.
                flags += "\u001f-Clink-arg=-Wl,-reproducible,-no_uuid";
            }
            info.Environment["CARGO_ENCODED_RUSTFLAGS"] = flags;
        }
        using var process = Start(info);
        using var stop = token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        try
        {
            // Reserve stdout for the command's JSON result.
            var output = new StringBuilder();
            var buffer = new char[8192];
            while (await process.StandardOutput.ReadAsync(buffer, token) is > 0 and var count)
            {
                if (!capture) Console.Error.Write(buffer, 0, count);
                else if (output.Length + count <= 16 << 20) output.Append(buffer, 0, count);
                else throw new InvalidDataException($"{program} metadata exceeds 16 MiB.");
            }
            await process.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException($"{program} failed with exit code {process.ExitCode}.");
            return output.ToString();
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static Process Start(ProcessStartInfo info)
    {
        try { return Process.Start(info) ?? throw new IOException($"Could not start {info.FileName}."); }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new IOException($"Could not start '{info.FileName}'. Check the project prerequisites and PATH. {error.Message}", error);
        }
    }
}
