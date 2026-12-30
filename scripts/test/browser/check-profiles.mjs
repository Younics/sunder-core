// Run the actual web storage adapter on an ephemeral loopback origin, with a
// fresh browser profile. No Sunder installation, real credentials or relay.
import { readFileSync } from "node:fs";
import { runBrowserCheck } from "./run-browser-check.mjs";

const chrome = process.argv[2];
if (!chrome) throw new Error("Pass the path to a Chromium executable.");
const files = new Map([
    ["/profiles.js", readFileSync(new URL("../../../languages/csharp/dotnet/host/Sunder.Browser/wwwroot/profiles.js", import.meta.url))],
    ["/checks.js", readFileSync(new URL("profiles.js", import.meta.url))],
]);
await runBrowserCheck(chrome, files);
console.log("Browser profiles: committed readback, key isolation, tamper rejection, concurrent staging, asset reuse and forget passed.");
