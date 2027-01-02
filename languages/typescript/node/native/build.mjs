// Maintainer build only. Package authors receive the completed adapter in
// sunder-native and never need a JS compiler, package manager or module cache.
import { build } from "esbuild";
import { readFile, mkdir, writeFile } from "node:fs/promises";
import { basename, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../", import.meta.url));
const shared = resolve(root, "packages/create-sunder-package/template-ui-node/src/views");
if (process.argv.length !== 3) throw new Error("Specify a fresh output directory.");
const outdir = resolve(process.argv[2]);
const result = await build({
  absWorkingDir: root, entryPoints: ["native/view.mjs"], bundle: true, format: "esm", platform: "browser",
  target: "es2023", minify: true, charset: "utf8", outdir, outExtension: { ".js": ".mjs" },
  write: false, metafile: true, loader: { ".woff2": "dataurl" },
  plugins: [{
    name: "shared-panel",
    setup(builder) {
      // npm overlays the DOM sources onto the common template during creation.
      builder.onResolve({ filter: /^\.\/(name\.mjs|styles\.css)$/ }, args =>
        args.importer.endsWith("/screen.mjs") || args.importer.endsWith("\\screen.mjs")
          ? { path: resolve(shared, args.path) } : undefined);
    },
  }],
});
const imports = Object.values(result.metafile.outputs).flatMap(output => output.imports);
if (imports.length !== 1 || imports[0].kind !== "url-token" ||
    !imports[0].path.startsWith("data:font/woff2;base64,") ||
    result.outputFiles.map(f => basename(f.path)).sort().join() !== "view.css,view.mjs")
  throw new Error("The browser adapter must be self-contained.");
const license = await readFile(resolve(root, "node_modules/@fontsource-variable/inter/LICENSE"), "utf8");
if (!license.includes("SIL OPEN FONT LICENSE") || license.includes("*/")) throw new Error("Expected Inter OFL.");
await mkdir(outdir, { recursive: true });
for (const file of result.outputFiles) {
  const notice = file.path.endsWith(".css") ? `\n/*! ${license.trim()} */\n` : "";
  await writeFile(file.path, (file.text + notice).replaceAll("\r\n", "\n"), { flag: "wx" });
}
