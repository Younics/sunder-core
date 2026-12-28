import { readFileSync } from "node:fs";
import { runBrowserCheck } from "./run-browser-check.mjs";

const chrome = process.argv[2];
if (!chrome) throw new Error("Pass the path to a Chromium executable.");
await runBrowserCheck(chrome, new Map([
    ["/scanner.js", readFileSync(new URL("../../../languages/csharp/dotnet/host/Sunder.Browser/wwwroot/scanner.js", import.meta.url))],
    ["/checks.js", readFileSync(new URL("scanner.js", import.meta.url))],
]));
console.log("Browser scanner: review, fallback, permission races, cancellation and track cleanup passed.");
