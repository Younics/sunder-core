using System.Text;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;

namespace Sunder.Native.Package;

internal static class Starter
{
    internal static Definition Create(string root, string id, string name, string worker, string? language)
    {
        var package = new Definition(3, id, name, "Send a name to your Worker for a greeting.", "1.0.0",
            Tool.Version, worker, language is null ? null : new Panel(language, [id + ".greetings:greetings:greet"]));
        package.Validate();
        if (!SunderPackageNames.IsCanonicalId(id + ".greetings.provider"))
            throw new InvalidDataException("A starter package ID can contain at most 109 characters including dots.");
        GeneratedOutputPathSafety.EnsureSafeAncestors(root, true, "project location");
        if (GeneratedOutputPathSafety.PathExists(root)) throw new IOException("Choose a directory that does not exist.");
        var stage = root + ".new-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stage);
        try
        {
            void Put(string relative, string text)
            {
                var path = Path.Combine(stage, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text.TrimEnd().ReplaceLineEndings("\n") + "\n");
            }
            Put(NativeProject.FileName, Json.Pretty(package));
            Put(".gitignore", "/build/\n/dist/\n/target/");
            Put("README.md", Guide(package));
            Directory.CreateDirectory(Path.Combine(stage, "assets"));
            File.WriteAllBytes(Path.Combine(stage, "assets/icon.png"), Tool.Resource("starter/icon.png"));
            Put("src/services/greetings.sunder.json", Tool.Template("greetings.sunder.json"));
            var service = "greetings." + Tool.Extension(worker);
            Put("src/services/" + service, Tool.Template(service));
            if (language is not null)
            {
                var view = "main." + Tool.Extension(language);
                Put("src/views/" + view, Tool.Template(view));
            }
            Put("tests/greetings.json", Json.Pretty(new[] { "Sunder App", "Ada", "🌻  Noor", "a\0b" }
                .Select(value => new { service = "greetings", method = "greet", request = new { name = value },
                    expected = $"Hello from {name}: {value}" })));
            if (package.UsesRust) Put("Cargo.toml", Cargo(package));
            if (worker != "rust") Put("CMakeLists.txt", CMake(worker));
            _ = NativeProject.Load(stage);
            Directory.Move(stage, root);
            return package;
        }
        finally { SunderArchiveFileSystem.TryDeleteDirectory(stage); }
    }

    private static string Cargo(Definition project)
    {
        var source = new StringBuilder("""
            [package]
            name = "sunder-panel"
            version = "1.0.0"
            edition = "2024"
            rust-version = "1.88"
            publish = false
            autobins = false
            autotests = false

            [workspace]

            [profile.release]
            opt-level = "s"
            codegen-units = 1
            lto = "thin"
            strip = "symbols"
            """);
        var crate = $"package = \"{Tool.RustCrate}\", version = \"={Tool.Sdk("rust")}\", default-features = false";
        if (project.Worker == "rust") source.Append($$"""


            [[bin]]
            name = "worker"
            path = "build/generated/worker.rs"

            [target.'cfg(not(target_arch = "wasm32"))'.dependencies]
            sunder = { {{crate}}, features = ["worker"] }
            """);
        if (project.Ui?.Language == "rust") source.Append($$"""


            [lib]
            name = "panel"
            path = "build/generated/view.rs"
            crate-type = ["cdylib"]

            [target.'cfg(target_arch = "wasm32")'.dependencies]
            sunder = { {{crate}}, features = ["ui"] }
            """);
        return source.ToString();
    }

    private static string CMake(string worker)
    {
        var cpp = worker == "cpp";
        return $$"""
            cmake_minimum_required(VERSION 3.24)
            project(SunderPanel LANGUAGES {{(cpp ? "CXX" : "C")}})
            set(CMAKE_MSVC_RUNTIME_LIBRARY MultiThreaded)
            find_package(Sunder {{Tool.Sdk(worker)}} EXACT CONFIG REQUIRED NO_DEFAULT_PATH PATHS "${Sunder_DIR}")

            add_executable(worker build/generated/worker.{{worker}} src/services/greetings.{{worker}})
            target_include_directories(worker PRIVATE build/generated)
            target_compile_features(worker PRIVATE {{(cpp ? "cxx_std_20" : "c_std_17")}})
            target_link_libraries(worker PRIVATE Sunder::{{(cpp ? "Cpp" : "C")}})
            if(MSVC)
              target_compile_options(worker PRIVATE /utf-8 /W4{{(cpp ? " /EHsc" : "")}})
              target_link_options(worker PRIVATE /Brepro)
            else()
              target_compile_options(worker PRIVATE -Wall -Wextra -Wpedantic
                "-ffile-prefix-map=${CMAKE_CURRENT_SOURCE_DIR}=/package"
                "-ffile-prefix-map=${Sunder_INCLUDE_DIR}=/sunder/include")
              if(APPLE)
                target_link_options(worker PRIVATE -fuse-ld=lld -Wl,-dead_strip $<$<CONFIG:Release>:-Wl,-S,-x>)
              else()
                # Linked objects can carry debug paths even in Release builds.
                target_link_options(worker PRIVATE $<$<CONFIG:Release>:-s>)
              endif()
              if(MINGW)
                target_link_options(worker PRIVATE -Wl,--no-insert-timestamp)
              endif()
            endif()
            """;
    }

    private static string Guide(Definition project)
    {
        var lines = new List<string> { $"- `sunder-native` {project.ToolVersion} and the `sunder` CLI for local development." };
        lines.Add("- On macOS, install the Xcode command line tools and put LLVM's `ld64.lld` on PATH.");
        if (project.UsesRust) lines.Add("- Rust 1.88 or newer with Cargo. Review and commit `Cargo.lock` after the first build.");
        if (project.Ui?.Language == "rust") lines.Add("- The Wasm standard library: `rustup target add wasm32-unknown-unknown`.");
        if (project.Worker != "rust")
        {
            lines.Add($"- Verify and extract Sunder {Tool.Sdk("c")} for this platform. Set `SUNDER_SDK` to its root.");
            lines.Add($"- CMake 3.24+, Ninja and a {(project.Worker == "cpp" ? "C++20" : "C17")} compiler matching that SDK.");
        }
        if (project.Ui is { Language: not "rust" })
            lines.Add("- LLVM Clang with a wasm32 target and `wasm-ld` on PATH. Set `SUNDER_WASM_CC` or `SUNDER_WASM_CXX` for a separate compiler.");
        var view = project.Ui is null ? "" : $"""

            The panel opens with a greeting for **Sunder App**. Enter `Ada` and press Enter or **Say hello**.
            Edit `src/views/main.{Tool.Extension(project.Ui.Language)}` to change the labels, submit a request or handle a reply.
            Each accepted call completes once. Check cancellation before using a result.
            """;
        return $"""
            # Sunder package · {project.Id}

            The greeting runs in a native Worker on your Host.{view}

            ## Prerequisites

            {string.Join("\n", lines)}

            ## Build, test and run

            ```sh
            sunder-native test
            sunder-native build --locked
            sunder dev package validate dist/sunder-dev
            ```

            Review the development files and the complete content identity. Native code runs
            with your account's access. For trusted code, replace `CONTENT_SHA256` with the
            reviewed identity and run:

            ```sh
            sunder dev package run dist/sunder-dev --approve-native-worker CONTENT_SHA256
            ```

            Edit `src/services/greetings.{Tool.Extension(project.Worker)}` to change the greeting and update
            `tests/greetings.json` to match. Change `src/services/greetings.sunder.json`
            only when the interface changes. Run `sunder-native generate` to refresh
            bindings for your editor. Build, test and pack do this automatically.
            Package metadata and explicit view permissions live in `sunder.package.json`.
            Keep generated files in `build/` and `dist/` out of source control.

            ## Package

            ```sh
            sunder-native pack --locked
            sunder dev package validate dist/{project.Id}.{project.Version}.sunderpkg
            ```

            This archive targets the current Host platform. Recheck the identity and
            approve the new bytes separately after changes.
            """;
    }
}
