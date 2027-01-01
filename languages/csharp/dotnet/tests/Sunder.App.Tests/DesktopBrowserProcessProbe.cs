using System;
using System.IO;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Sunder.App.Services;

internal static class DesktopBrowserProcessProbe
{
    private static int Main(string[] args)
    {
        if (args[1] == "stall")
        {
            using var input = Console.OpenStandardInput();
            input.ReadExactly(new byte[input.ReadByte()]);
            if (input.ReadByte() != 1) return 1;
            File.WriteAllText(Path.Combine(args[0], "waiting"), "");
            return input.ReadByte() == -1 ? 0 : 1;
        }
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", name.Name + ".dll"));
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        return Guard(args).GetAwaiter().GetResult();
    }

    private static Task<int> Guard(string[] args)
        => DesktopBrowserGuard.RunAsync(link =>
        {
            var browser = new DesktopBrowser(args[0], Environment.ProcessPath!, link);
            var start = browser.StartInfo;
            start.FileName = "node";
            start.ArgumentList.Clear();
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(args[1] switch
            {
                "early" => "process.exit(1)",
                "helper" => """
                    const fs = require("node:fs");
                    const child = require("node:child_process").spawn(process.execPath, ["-e", "setTimeout(()=>{},30000)"],
                        {detached:true, stdio:"ignore"});
                    child.unref();
                    fs.writeFileSync("helper", String(child.pid));
                    setInterval(() => { if (fs.existsSync("close")) process.exit(0); }, 20);
                    """,
                "close" => "setInterval(() => { if (require('fs').existsSync('close')) process.exit(0); }, 20)",
                _ => "setTimeout(() => {}, 30000)",
            });
            return browser;
        });
}
