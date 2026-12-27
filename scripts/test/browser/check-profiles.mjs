// Run the actual web storage adapter on an ephemeral loopback origin, with a
// fresh browser profile. No Sunder installation, real credentials or relay.
import { spawn } from "node:child_process";
import { once } from "node:events";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { randomUUID } from "node:crypto";

const chrome = process.argv[2];
if (!chrome) throw new Error("Pass the path to a Chromium executable.");
const files = new Map([
    ["/profiles.js", readFileSync(new URL("../../../languages/csharp/dotnet/host/Sunder.Browser/wwwroot/profiles.js", import.meta.url))],
    ["/checks.js", readFileSync(new URL("profiles.js", import.meta.url))],
]);
const id = randomUUID();
const { promise, resolve, reject } = Promise.withResolvers();
const server = createServer((request, response) => {
    const origin = `http://127.0.0.1:${server.address().port}`;
    if (`http://${request.headers.host}` === origin) {
        if (request.method === "GET" && request.url === `/${id}`) {
            response.writeHead(200, { "Content-Type": "text/html", "Referrer-Policy": "no-referrer" });
            return response.end('<script type="module" src="/checks.js"></script>');
        }
        if (request.method === "GET" && files.has(request.url)) {
            response.writeHead(200, { "Content-Type": "text/javascript" });
            return response.end(files.get(request.url));
        }
        if (request.method === "POST" && request.headers.origin === origin && request.url === `/${id}`) {
            const result = request.headers["x-check"];
            response.writeHead(204).end();
            return result === "pass" ? resolve() : reject(new Error(`Browser storage check failed: ${result}`));
        }
    }
    response.writeHead(404).end();
});
const root = mkdtempSync(join(tmpdir(), "sunder-browser-test-"));
let browser, exit, deadline;
try {
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    browser = spawn(chrome, ["--headless", "--no-first-run", "--disable-background-networking",
        `--user-data-dir=${root}`, `http://127.0.0.1:${server.address().port}/${id}`], { stdio: "ignore" });
    exit = once(browser, "exit");
    exit.then(() => reject(new Error("Browser exited before reporting.")), reject);
    deadline = setTimeout(() => reject(new Error("Browser storage check timed out.")), 30000);
    await promise;
    console.log("Browser profiles: committed readback, key isolation, tamper rejection, concurrent staging and forget passed.");
} finally {
    clearTimeout(deadline);
    server.close();
    server.closeAllConnections();
    if (browser?.pid && browser.exitCode === null && browser.signalCode === null) {
        browser.kill();
        await exit;
    }
    rmSync(root, { recursive: true, force: true, maxRetries: 3 });
}
