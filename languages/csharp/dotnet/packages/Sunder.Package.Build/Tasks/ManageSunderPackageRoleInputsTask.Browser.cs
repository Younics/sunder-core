using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Sunder.Package.Build.Authoring;
using Sunder.Package.Build.Rpc.Authoring;
using static Sunder.Package.Build.Authoring.SunderPrebuiltRoleInputs;

namespace Sunder.Package.Build.Tasks;

public sealed partial class ManageSunderPackageRoleInputsTask
{
    internal const string BrowserSymbol = "SUNDER_BROWSER";

    private static HashSet<string> CompilerSymbols(IReadOnlyDictionary<string, string> properties)
        => (properties.GetValueOrDefault("DefineConstants") ?? "")
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    // Pack revalidates every input under lease, including the alternate evaluation
    // of the producer. Carry its capture on the same RID item across that boundary.
    private static readonly string[] BrowserMetadata = ["Frame", "Sha256", "ExternalLocations"];

    private ITaskItem CaptureWithBrowser()
    {
        var native = CapturedInputs.Single();
        var separate = Frame(native).Properties.GetValueOrDefault("SunderPackageBrowserCompile") == "true";
        if (BrowserInputs.Length != (separate ? 1 : 0))
            throw Invalid("The separate Browser App requires its own evaluated inputs.");
        if (!separate) return native;
        var browser = BrowserInputs.Single();
        foreach (var key in new[] { "SourceRoot", "ToolDirectory", "SdkDirectory" })
            if (native.GetMetadata(key) != browser.GetMetadata(key))
                throw Invalid("The Browser and native App must share reviewed source and tool roots.");
        var result = new TaskItem(native);
        foreach (var key in BrowserMetadata) result.SetMetadata("Browser" + key, browser.GetMetadata(key));
        return result;
    }

    private SunderPrebuiltRole? ValidateBrowserCapture(ITaskItem input, SunderPrebuiltFrame native, SunderPrebuiltEvidence evidence)
    {
        var separate = native.Properties.GetValueOrDefault("SunderPackageBrowserCompile") == "true";
        if (separate != (evidence.BrowserApp is not null) || separate != (input.GetMetadata("BrowserFrame").Length != 0))
            throw Invalid("The Browser App compilation evidence differs from the selected producer.");
        if (evidence.BrowserApp is not { } browser) return null;
        var avalonia = native.Properties.GetValueOrDefault("AvaloniaUi") == "true";
        if ((native.Properties.GetValueOrDefault("SunderPackageBrowser") == "true") == avalonia
            || evidence.RolePlan.HasApp == avalonia || browser.App.Role != "app")
            throw Invalid("The managed presentation compilation does not match the selected producer.");

        var capture = new TaskItem(input);
        foreach (var key in BrowserMetadata) capture.SetMetadata(key, input.GetMetadata("Browser" + key));
        var current = Frame(BindPrivatePackageIdentity(capture, native.PackageId));
        SunderPrebuiltSdkInputs.RequireEqual(current, browser.Inputs);
        VerifyCapture(capture);
        RequireMatchingBrowserInputs(native, current);
        RequireHash(browser.PlanSha256);
        RequireHash(browser.InputFingerprint);
        if (avalonia)
        {
            var root = JsonNode.Parse(browser.App.Receipt)!;
            var projected = SunderRpcAuthoringDocuments.ParseAuthoringReceiptProjection(Encoding.UTF8.GetBytes(browser.App.Receipt),
                native.ContractLockSha256, native.PackageId, native.PackageVersion);
            if (root["role"]?.GetValue<string>() != "app" || root["inputFingerprint"]?.GetValue<string>() != browser.InputFingerprint
                || projected.Manifest.ContractBundles!.Any(bundle => bundle!.Source != "owned")
                || projected.Manifest.PackageApiImports is { Count: > 0 })
                throw Invalid("Avalonia UI requires a matching managed receipt with only owned services.");
        }
        else RequireMatchingBrowserReceipt(evidence.RolePlan.Roles[1].Receipt, browser.App.Receipt, browser.InputFingerprint);
        return browser.App;
    }

    internal static void RequireMatchingBrowserInputs(SunderPrebuiltFrame native, SunderPrebuiltFrame browser)
    {
        var symbols = CompilerSymbols(native.Properties);
        if (!symbols.Add(BrowserSymbol) || !symbols.SetEquals(CompilerSymbols(browser.Properties)))
            throw Invalid($"The separate App compilation must add only the reserved {BrowserSymbol} symbol.");
        // The files and package references used for presentation may differ.
        // Keep the source tree, toolset, restored graph, generators, imports,
        // package assets and policy fixed across both evaluations.
        var properties = new SortedDictionary<string, string>(native.Properties, StringComparer.Ordinal)
        {
            ["DefineConstants"] = browser.Properties["DefineConstants"],
        };
        Equal(native with { Properties = properties, Items = browser.Items, ExternalInputs = browser.ExternalInputs },
            browser, "Browser App project, source and settings");
        static SunderPrebuiltFile[] CommonInputs(SunderPrebuiltFrame frame) => frame.ExternalInputs
            .Where(file => file.Path.Split(':', 2)[0] is not ("compile" or "resource" or "reference" or "project" or "project-tree"))
            .ToArray();
        Equal(CommonInputs(native), CommonInputs(browser), "Browser App common inputs");
    }

    internal static void RequireMatchingBrowserReceipt(string native, string browser, string fingerprint)
    {
        // Recompilation changes the source fingerprint, never the App's API
        // identities, model projections, import evidence or consumer rights.
        var expected = JsonNode.Parse(native)!.AsObject();
        expected["inputFingerprint"] = fingerprint;
        if (!JsonNode.DeepEquals(expected, JsonNode.Parse(browser)))
            throw Invalid("The separate Browser App must retain the native App receipt and consumer rights.");
    }
}
