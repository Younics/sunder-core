import { execFileSync } from "node:child_process";
import { mkdirSync } from "node:fs";

mkdirSync("bundle", { recursive: true });
const options = { stdio: "inherit" };
if (process.argv[2] === "rust") {
  execFileSync("rustc", [
    "--edition=2024", "--target=wasm32-unknown-unknown", "--crate-type=cdylib",
    "-Cpanic=abort", "-Copt-level=z", "-Cstrip=symbols", "-Clink-arg=-zstack-size=8192",
    "-Clink-arg=--initial-memory=65536", "-Clink-arg=--max-memory=65536",
    "src/views/panel.rs", "-o", "bundle/panel.wasm",
  ], options);
} else if (process.argv[2] === "c" || process.argv[2] === "cpp") {
  const cpp = process.argv[2] === "cpp";
  execFileSync(cpp ? "clang++" : "clang", [
    ...(cpp ? ["-std=c++20", "-fno-exceptions", "-fno-rtti"] : ["-std=c17"]),
    "--target=wasm32-unknown-unknown", "-Oz", "-ffreestanding", "-nostdlib", "-Wall",
    "-Wl,--no-entry,--export=heading,--export=placeholder,--export=action,--export-memory,--strip-all",
    "-Wl,--initial-memory=65536,--max-memory=65536,-z,stack-size=8192",
    cpp ? "src/views/panel.cpp" : "src/views/panel.c", "-o", "bundle/panel.wasm",
  ], options);
} else {
  throw new Error("Run npm run wasm to compile the panel.");
}
