import {readFileSync} from "node:fs";
import {runBrowserCheck} from "./run-browser-check.mjs";

const chrome = process.argv[2];
if (!chrome) throw new Error("Pass the path to a Chromium executable.");
const shell = new URL("../../../languages/csharp/dotnet/host/Sunder.Browser/wwwroot/", import.meta.url);
await runBrowserCheck(chrome, new Map([
    ["/checks.js", readFileSync(new URL("ui.js", import.meta.url))],
    ["/surface.js", readFileSync(new URL("surface.js", shell))],
    ["/shell.css", readFileSync(new URL("shell.css", shell))],
    ["/presentation.html", readFileSync(new URL("presentation.html", shell))],
]));
console.log("Portable UI: module isolation, mixed panes, assets, calls, links, input, suspension and retirement passed.");
