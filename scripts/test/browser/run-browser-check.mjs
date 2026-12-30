import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { once } from "node:events";
import { mkdtempSync, rmSync } from "node:fs";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { extname, join } from "node:path";

const types = { ".js": "text/javascript", ".wasm": "application/wasm", ".html": "text/html",
    ".json": "application/json", ".css": "text/css" };

// A fresh browser profile on loopback. Only the parent can report a result.
// The server exposes an explicit in-memory file set, never a build directory.
export async function runBrowserCheck(chrome, files, timeout = 30000) {
    const path = "/" + randomUUID();
    const { promise, resolve, reject } = Promise.withResolvers();
    const server = createServer((request, response) => {
        const origin = `http://127.0.0.1:${server.address().port}`;
        if (`http://${request.headers.host}` === origin) {
            if (request.method === "GET" && request.url === path) {
                response.writeHead(200, { "Content-Type": "text/html", "Referrer-Policy": "no-referrer" });
                return response.end('<script type="module" src="/checks.js"></script>');
            }
            if (request.method === "GET" && files.has(request.url)) {
                if (request.url.startsWith("/package/")) {
                    response.setHeader("Access-Control-Allow-Origin", "null");
                    response.setHeader("Content-Security-Policy", `default-src 'none'; script-src 'wasm-unsafe-eval' ${origin}/package/; ` +
                        `style-src 'unsafe-inline'; connect-src ${origin}/package/; img-src data:; form-action 'none'; base-uri 'none'`);
                }
                response.writeHead(200, { "Content-Type": types[extname(request.url)] ?? "application/octet-stream" });
                return response.end(files.get(request.url));
            }
            if (request.method === "POST" && request.headers.origin === origin && request.url === path) {
                const result = request.headers["x-check"];
                response.writeHead(204).end();
                return result === "pass" ? resolve() : reject(new Error(`Browser check failed: ${result}`));
            }
        }
        response.writeHead(404).end();
    });
    const root = mkdtempSync(join(tmpdir(), "sunder-browser-test-"));
    let browser, exit, deadline;
    try {
        server.listen(0, "127.0.0.1");
        await once(server, "listening");
        browser = spawn(chrome, ["--headless", "--no-first-run", "--disable-background-networking", "--no-proxy-server",
            "--host-resolver-rules=EXCLUDE 127.0.0.1, MAP * ~NOTFOUND",
            `--user-data-dir=${root}`, `http://127.0.0.1:${server.address().port}${path}`], { stdio: "ignore" });
        exit = once(browser, "exit");
        exit.then(() => reject(new Error("Browser exited before reporting.")), reject);
        deadline = setTimeout(() => reject(new Error("Browser check timed out.")), timeout);
        await promise;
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
}
