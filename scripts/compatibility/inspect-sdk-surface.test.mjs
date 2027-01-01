import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import test from "node:test";

test("SDK inventory distinguishes service authoring, manual integration and generated support across entry points", () => {
  const inspector = fileURLToPath(new URL("./inspect-sdk-surface.mjs", import.meta.url));
  const report = JSON.parse(execFileSync(process.execPath, [inspector], { encoding: "utf8", maxBuffer: 4 * 1024 * 1024 }));
  assert.equal(report.classificationIsVisibility, false);
  const actual = new Map();
  for (const { assembly, types } of report.dotnet) {
    for (const { name, category } of types) actual.set(`${assembly}:${name}`, category);
  }
  for (const { entry, exports } of report.npm) {
    for (const { name, category } of exports) actual.set(`${entry}:${name}`, category);
  }
  function check(entry, expected) {
    assert.deepEqual(Object.fromEntries(Object.keys(expected).map(name => [name, actual.get(`${entry}:${name}`)])), expected, entry);
  }
  check("Sunder.Sdk", {
    "Sunder.Sdk.Abstractions.ISunderAppPackageModule": "advanced",
    "Sunder.Sdk.Abstractions.ISunderAppContributionRegistry": "advanced",
    "Sunder.Sdk.Abstractions.PackageViewRegistration": "advanced",
    "Sunder.Sdk.Services.SunderRpcConsumerViewAttribute": "advanced",
    "Sunder.Sdk.Services.SunderRpcDynamicUseAttribute": "advanced",
    "Sunder.Sdk.Services.SunderAppUseAttribute": "author",
    "Sunder.Sdk.Services.SunderServiceAttribute": "author",
    "Sunder.Sdk.Services.SunderContent": "author",
    "Sunder.Sdk.Rpc.SunderRpcServiceCall": "generated-runtime-support",
  });
  check("Sunder.Sdk.Avalonia", {
    "Sunder.Sdk.Avalonia.IAvaloniaPackageContributionRegistry": "advanced",
    "Sunder.Sdk.Avalonia.AvaloniaPackageContributionRegistryExtensions": "advanced",
    "Sunder.Sdk.Avalonia.Hosting.GeneratedAppView": "generated-runtime-support",
    "Sunder.Sdk.Avalonia.IPackageNativeBrowser": "author",
  });
  const common = {
    RpcContractDescriptorV1: "advanced", RpcCallScope: "advanced", RpcProviderHandler: "advanced",
    declareRpcView: "advanced", declareRpcUse: "advanced", ApiTransport: "advanced", RpcInvoker: "advanced",
    RpcInvocationContext: "advanced", createApiContext: "advanced", validateRpcInstance: "advanced",
    ServiceContext: "author", SunderContent: "author", ServiceReference: "author", ServiceDomainError: "author",
  };
  check("@younics/sunder-sdk", {
    ...common, defineService: "author", WorkerContext: "author", runWorker: "advanced", ApiProvider: "advanced",
    FrameDecoder: "advanced", SUNDER_WORKER_PROTOCOL: "advanced", isPackageId: "advanced",
  });
  check("@younics/sunder-sdk/browser", {
    ...common, BrowserRpcProvider: "advanced", SunderBrowserRpc: "advanced", createBrowserContext: "author",
  });
  check("@younics/sunder-sdk/core", { RpcInvoker: "advanced", JsonValue: "author" });
  check("@younics/sunder-sdk/ui", { createUiContext: "author", uiSettings: "author", UiContext: "author",
    UiMount: "author", UiView: "author", UiServices: "advanced", UiCall: "advanced", UiReply: "advanced" });
  check("@younics/sunder-sdk/react", { ApiProvider: "author", useApi: "author" });
  check("@younics/sunder-sdk/generated", { ServiceDomainError: "generated-runtime-support", RpcDomainError: "generated-runtime-support" });
  check("@younics/sunder-package-tool", { LoadedProject: "build-tooling" });
});
