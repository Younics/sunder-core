namespace Sunder.App.Services;

internal sealed partial class AppWebContentServer
{
    // Only embedded shell assets exist on this origin. Never add package
    // scripts, package HTML, credentials or a general-purpose content route.
    internal static AppWebContentServer StartCompanion()
    {
        const string shell = "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; frame-src 'self'; " +
            "frame-ancestors 'none'; base-uri 'none'; form-action 'none'; connect-src 'none'";
        const string sandbox = "sandbox allow-scripts; default-src 'none'; frame-ancestors 'self'; " +
            "base-uri 'none'; form-action 'none'; script-src blob: 'unsafe-inline' 'wasm-unsafe-eval'; " +
            "style-src 'unsafe-inline'; img-src blob: data:; font-src blob: data:; connect-src 'none'";
        const string page = """
            <!doctype html><meta charset="utf-8"><meta name="referrer" content="no-referrer">
            <style>
            body { margin:0; overflow:clip; background:#19191c }
            .drawer-edge { position:absolute; inset:0 auto 0 0; width:20px; z-index:2; touch-action:none; pointer-events:none }
            #sunder:has(iframe.compact) ~ .drawer-edge { pointer-events:auto }
            </style>
            <main id="sunder"></main><script type="module" src="./desktop.js"></script>
            """;
        var files = new Dictionary<string, SnapshotFile>(StringComparer.Ordinal)
        {
            ["desktop.html"] = new("text/html", System.Text.Encoding.UTF8.GetBytes(page), shell),
            ["desktop.js"] = new("text/javascript", Embedded("desktop.js")),
            ["surface.js"] = new("text/javascript", Embedded("surface.js")),
            ["presentation.html"] = new("text/html", Embedded("presentation.html"), sandbox),
        };
        return Start(new Dictionary<string, ContentFile>(), new HashSet<string>(), "desktop.html", files);

        static byte[] Embedded(string name)
        {
            using var stream = typeof(AppWebContentServer).Assembly.GetManifestResourceStream("Companion." + name)
                ?? throw new InvalidDataException("Missing companion resource.");
            using var data = new MemoryStream();
            stream.CopyTo(data);
            return data.ToArray();
        }
    }
}
