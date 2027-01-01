using System.Diagnostics;
using System.Reflection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Sunder.Host.Contracts;
using Sunder.Host.Supervisor;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;

Sunder.LinuxProcessDisplayName.Set("Sunder Supervis");
var options = HostStartupOptions.Parse(args);
Environment.SetEnvironmentVariable(RuntimeResourcePolicyEnvironment.PolicyFilePathVariable, null);
Environment.SetEnvironmentVariable(RuntimeResourcePolicyEnvironment.LaunchPayloadVariable, null);
var deploymentDirectory = OperatingSystem.IsMacOS()
    ? Sunder.MacOsSupervisorBundle.PayloadDirectory(AppContext.BaseDirectory)
    : AppContext.BaseDirectory;
HostDeploymentIdentityVerifier.Validate(deploymentDirectory, options.DeploymentIdentity);
Sunder.MacOsProcessDisplay.Register("Sunder Supervisor");
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel =>
    kestrel.Limits.MaxRequestBodySize = RuntimeRequestSizeLimits.DefaultMaxRequestBodyBytes);
if (builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
{
    throw new InvalidOperationException(
        "Configured Kestrel endpoints are not supported by the local Sunder Host. Configure one loopback URL with --urls or ASPNETCORE_URLS instead.");
}
var listenUrl = HostListenUrlValidator.ParseAndValidateLocal(builder.Configuration["urls"]);
builder.WebHost.UseUrls(listenUrl);

var externalToken = Environment.GetEnvironmentVariable("SUNDER_RUNTIME_BEARER_TOKEN");
Environment.SetEnvironmentVariable("SUNDER_RUNTIME_BEARER_TOKEN", null);
if (string.IsNullOrWhiteSpace(externalToken))
{
    externalToken = RuntimeBearerToken.Create();
}

var configuredConnectionPath = Environment.GetEnvironmentVariable("SUNDER_RUNTIME_CONNECTION_FILE");
Environment.SetEnvironmentVariable("SUNDER_RUNTIME_CONNECTION_FILE", null);
var hostStateRoot = options.HostStateRoot ?? HostStatePaths.GetDefaultRootPath();
var runtimeStateRoot = options.RuntimeStateRoot ?? RuntimeLocalState.GetRootPath();
var externalConnectionPath = string.IsNullOrWhiteSpace(configuredConnectionPath)
    ? Path.Combine(hostStateRoot, "connection", "host.json")
    : Path.GetFullPath(configuredConnectionPath);
HostRuntimeStatePathValidator.Validate(
    hostStateRoot,
    runtimeStateRoot,
    externalConnectionPath,
    options.RuntimeHostPath,
    deploymentDirectory,
    options.RuntimeResourcePolicyFilePath);
var workerConnectionPath = Path.Combine(
    hostStateRoot,
    "connection",
    "runtime-worker.json");
var hostId = new HostIdentityStore(hostStateRoot).LoadOrCreateHostId();
var supervisorInstanceId = Guid.NewGuid();
var hostFeatures = new List<string>
{
    HostProtocolFeatures.RuntimeGatewayV1,
    HostProtocolFeatures.RuntimeLifecycleV1,
    HostProtocolFeatures.DurableOperationsV1,
    HostProtocolFeatures.RuntimeStartupDiagnosticsV1,
    HostProtocolFeatures.CompanionManagementV1,
    HostProtocolFeatures.CompanionStacksV1,
    HostProtocolFeatures.CompanionWorkerSettingsV1,
    HostProtocolFeatures.CompanionSyncV1,
    HostProtocolFeatures.CompanionDirectV1,
};
if (options.AppManaged) hostFeatures.Add(HostProtocolFeatures.AppManagedQuitV1);
var localBrowser = new Uri(listenUrl) == new Uri(HostListenUrlValidator.DefaultListenUrl);
if (localBrowser) hostFeatures.Add(HostProtocolFeatures.CompanionLoopbackV1);
if (localBrowser) hostFeatures.Add(HostProtocolFeatures.BrowserWorkspaceV1);
var desktopAssets = DesktopAssets.Installed();
if (desktopAssets is not null) hostFeatures.Add(HostProtocolFeatures.DesktopWorkspaceV1);
if (options.AppManaged && (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()))
    hostFeatures.Add(HostProtocolFeatures.PermissionChecksV1);

builder.Services.AddSingleton(new HostBearerTokenValidator(externalToken));
builder.Services.AddSingleton(provider =>
{
    var worker = provider.GetRequiredService<RuntimeWorkerCoordinator>();
    var log = provider.GetRequiredService<ILogger<CompanionTunnel>>();
    var tunnel = new CompanionTunnel(() => worker.GetWorkerConnection() is not null,
        reportFailure: kind => log.LogWarning("A companion session ended unexpectedly ({FailureKind}).", kind),
        workers: worker);
    return new CompanionOwner(hostId, supervisorInstanceId, () => new CompanionIdentityStore(hostStateRoot, hostId),
        tunnel: tunnel, localBrowser: localBrowser, desktopAssets: desktopAssets, desktopWorker: worker,
        desktopPreferences: new DesktopPreferenceStore(hostStateRoot, hostId));
});
builder.Services.AddSingleton(new HostLifecycleStore(hostStateRoot));
builder.Services.AddSingleton(provider => new RuntimeWorkerCoordinator(
    options.RuntimeHostPath,
    workerConnectionPath,
    options.WorkerStartupTimeout,
    provider.GetRequiredService<HostLifecycleStore>(),
    runtimeStateRoot: runtimeStateRoot,
    runtimeResourcePolicyFilePath: options.RuntimeResourcePolicyFilePath,
    reportResourcePolicyDiagnostic: message =>
        provider.GetRequiredService<ILogger<RuntimeWorkerCoordinator>>()
            .LogWarning("{RuntimeResourcePolicyDiagnostic}", message)));
builder.Services.AddSingleton<IRuntimeWorkerConnectionSource>(provider =>
    provider.GetRequiredService<RuntimeWorkerCoordinator>());
builder.Services.AddSingleton<RuntimeGateway>();
builder.Services.AddSingleton<HostRuntimeResetChallengeService>();

await using var app = builder.Build();
if (localBrowser) app.UseCompanionLoopback();
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (HostLifecycleConflictException exception) when (!context.Response.HasStarted)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = exception.Code };
        if (exception.ActiveOperationId is not null)
        {
            extensions["activeOperationId"] = exception.ActiveOperationId;
        }
        await Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Host lifecycle conflict",
                detail: exception.Message,
                extensions: extensions)
            .ExecuteAsync(context);
    }
});
app.Use(async (context, next) =>
{
    var validator = context.RequestServices.GetRequiredService<HostBearerTokenValidator>();
    if (!validator.IsValid(context.Request.Headers.Authorization))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return;
    }
    await next(context);
});

app.MapGet("/api/host/handshake", () => Results.Ok(new HostHandshakeResponse(
    HostProtocol.Identity,
    HostProtocol.CurrentRevision,
    HostProtocol.MinimumSupportedRevision,
    HostProtocol.MaximumSupportedRevision,
    hostId,
    supervisorInstanceId,
    hostFeatures,
    CreateProductDiagnostics())
{
    DeploymentIdentity = options.DeploymentIdentity,
}));
app.MapGet("/api/host/v1/status", (RuntimeWorkerCoordinator worker) => Results.Ok(worker.GetStatus()));
app.MapCompanionOwner(supervisorInstanceId);
if (hostFeatures.Contains(HostProtocolFeatures.PermissionChecksV1))
{
    app.MapGet("/api/host/v1/permissions/{instanceId:guid}/{permission}", (Guid instanceId, string permission, HttpContext context) =>
    {
        if (instanceId != supervisorInstanceId) return Results.Conflict();
        if (!Sunder.SystemPermissionChecks.Supports(permission)) return Results.NotFound();
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new HostPermissionCheck(supervisorInstanceId, options.DeploymentIdentity,
            permission, Sunder.SystemPermissionChecks.Check(permission)));
    });
}
app.MapGet("/api/host/v1/operations/{operationId}", (
    string operationId,
    RuntimeWorkerCoordinator worker) =>
    worker.TryGetOperation(operationId, out var operation)
        ? Results.Ok(operation)
        : Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Host lifecycle operation not found",
            detail: $"Lifecycle operation '{operationId}' does not exist.",
            extensions: new Dictionary<string, object?> { ["code"] = "host.operation-not-found" }));
app.MapPost("/api/host/v1/runtime/start", async (
    HostLifecycleRequest request,
    RuntimeWorkerCoordinator worker,
    CancellationToken cancellationToken) =>
{
    ValidateLifecycleRequest(request);
    return CreateLifecycleSubmissionResult(await worker.SubmitStartAsync(request, cancellationToken));
});
app.MapPost("/api/host/v1/runtime/stop", async (
    HostLifecycleRequest request,
    RuntimeWorkerCoordinator worker,
    CancellationToken cancellationToken) =>
{
    ValidateLifecycleRequest(request);
    return CreateLifecycleSubmissionResult(await worker.SubmitStopAsync(request, cancellationToken));
});
app.MapPost("/api/host/v1/runtime/restart", async (
    HostLifecycleRequest request,
    RuntimeWorkerCoordinator worker,
    CancellationToken cancellationToken) =>
{
    ValidateLifecycleRequest(request);
    return CreateLifecycleSubmissionResult(await worker.SubmitRestartAsync(request, cancellationToken));
});
app.MapPost("/api/host/v1/shutdown", (HttpContext context, RuntimeWorkerCoordinator worker) =>
{
    if (string.Equals(context.Request.Query["mode"], "uninstall", StringComparison.Ordinal))
    {
        worker.PrepareForFastShutdown();
    }
    context.Response.OnCompleted(() =>
    {
        app.Lifetime.StopApplication();
        return Task.CompletedTask;
    });
    return Results.NoContent();
});
app.MapPost("/api/v1/system/shutdown", async (HttpContext context, RuntimeWorkerCoordinator worker) =>
{
    await worker.EnsureStoppedDurablyAsync(context.RequestAborted);
    return Results.NoContent();
});
if (options.AppManaged)
{
    app.MapPost("/api/host/v1/app-quit/{instanceId:guid}", async (Guid instanceId, HttpContext context, RuntimeWorkerCoordinator worker) =>
    {
        if (instanceId != supervisorInstanceId) return Results.Conflict();
        // Leave the durable desired state alone. A user Stop is persistent;
        // quitting a running desktop should allow normal startup next time.
        context.Response.OnCompleted(() => { app.Lifetime.StopApplication(); return Task.CompletedTask; });
        await worker.StopForSupervisorShutdownAsync();
        return Results.NoContent();
    });
}
app.MapPost("/api/v1/system/reset/prepare", (HostRuntimeResetChallengeService challenges) =>
{
    var challenge = challenges.Create();
    return Results.Ok(new RuntimeResetChallengeResponse(challenge.Challenge, challenge.ExpiresAtUtc)
    {
        SupportsBoundStateRoot = true,
        SupportsHostExecutedReset = true,
    });
});
app.MapPost("/api/v1/system/reset/drain", async (
    RuntimeResetConfirmRequest request,
    HostRuntimeResetChallengeService challenges,
    RuntimeWorkerCoordinator worker,
    CancellationToken cancellationToken) =>
{
    if (!request.RequireBoundStateRoot)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Runtime state conflict",
            detail: "The Runtime reset client must bind deletion to the Host-owned Runtime state root.",
            extensions: new Dictionary<string, object?> { ["code"] = "runtime.v1.conflict" });
    }
    if (!request.RequireHostExecutedReset)
    {
        return Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Runtime state conflict",
            detail: "The Runtime reset client must require reset execution while the Host retains lifecycle ownership.",
            extensions: new Dictionary<string, object?> { ["code"] = "runtime.v1.conflict" });
    }
    if (!challenges.TryConsume(request.Challenge))
    {
        return Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Runtime state conflict",
            detail: "The Runtime reset confirmation challenge is missing, expired, or already used.",
            extensions: new Dictionary<string, object?> { ["code"] = "runtime.v1.conflict" });
    }

    var executed = await worker.ResetRuntimeStateAsync(request.StartupCacheOnly, cancellationToken);
    return Results.Ok(new RuntimeResetDrainResponse(
        RuntimeStateDescriptor.ResetCategories.Select(static category => category.Id).ToArray())
    {
        CategoryResults = executed.Result.Categories.Select(static category => new RuntimeResetCategoryResult(
            category.Category,
            category.Status,
            RelativePaths: null)).ToArray(),
        HostExecutedReset = true,
        ReceiptRelativePath = executed.Result.ReceiptRelativePath,
        RuntimeStateRootPath = worker.RuntimeStateRootPath,
        RuntimeStateRootIdentity = executed.RootIdentity,
    });
});

var forwardedMethods = new[] { "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS" };
app.MapMethods("/api/handshake", ["GET"], (HttpContext context, RuntimeGateway gateway) => gateway.ForwardAsync(context));
app.MapPost("/api/v1/uploads/packages", (HttpContext context, RuntimeGateway gateway) => gateway.ForwardAsync(context))
    .WithMetadata(new RequestSizeLimitAttribute(RuntimeRequestSizeLimits.PackageUploadMaxRequestBodyBytes));
app.MapPost("/api/v1/uploads/stacks", (HttpContext context, RuntimeGateway gateway) => gateway.ForwardAsync(context))
    .WithMetadata(new RequestSizeLimitAttribute(RuntimeRequestSizeLimits.StackUploadMaxRequestBodyBytes));
app.MapPost("/api/v1/uploads/stack-media", (HttpContext context, RuntimeGateway gateway) => gateway.ForwardAsync(context))
    .WithMetadata(new RequestSizeLimitAttribute(RuntimeRequestSizeLimits.StackMediaUploadMaxRequestBodyBytes));
app.MapMethods("/api/v1/{**path}", forwardedMethods, (HttpContext context, RuntimeGateway gateway) => gateway.ForwardAsync(context))
    .WithMetadata(new RequestSizeLimitAttribute(RuntimeRequestSizeLimits.DefaultMaxRequestBodyBytes));

RuntimeConnectionInfo? externalConnection = null;
var workerCoordinator = app.Services.GetRequiredService<RuntimeWorkerCoordinator>();
try
{
    await app.StartAsync();
    var addresses = app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()?.Addresses;
    var boundAddress = addresses is { Count: 1 }
        ? addresses.Single()
        : throw new InvalidOperationException("The Sunder Host did not publish exactly one listener address.");
    externalConnection = new RuntimeConnectionInfo(new Uri(boundAddress), externalToken)
    {
        WorkerConnectionInfoPath = workerConnectionPath,
        AppManagedSupervisorInstanceId = options.AppManaged ? supervisorInstanceId : null,
    };
    RuntimeConnectionInfoStore.Save(externalConnection, externalConnectionPath);

    try
    {
        await workerCoordinator.ReconcileStartupAsync(app.Lifetime.ApplicationStopping);
    }
    catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested)
    {
    }
    catch (Exception exception)
    {
        app.Logger.LogError(exception, "Sunder Host started without a ready Runtime worker");
    }
    await app.WaitForShutdownAsync();
}
finally
{
    if (externalConnection is not null)
    {
        RuntimeConnectionInfoStore.DeleteIfMatches(externalConnection, externalConnectionPath);
    }
}

static HostProductVersionDiagnostics CreateProductDiagnostics()
{
    var assembly = Assembly.GetExecutingAssembly();
    var productVersion = FileVersionInfo.GetVersionInfo(assembly.Location).ProductVersion;
    var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    return new HostProductVersionDiagnostics(
        assembly.GetCustomAttribute<AssemblyTitleAttribute>()?.Title ?? "Sunder Supervisor",
        string.IsNullOrWhiteSpace(productVersion) ? "Development" : productVersion,
        string.IsNullOrWhiteSpace(informationalVersion) ? "Development" : informationalVersion);
}

static void ValidateLifecycleRequest(HostLifecycleRequest request)
{
    if (request.MutationId == Guid.Empty || request.ExpectedDeploymentGeneration < 0)
    {
        throw new BadHttpRequestException("A mutation ID and non-negative deployment generation are required.");
    }
}

static IResult CreateLifecycleSubmissionResult(HostLifecycleSubmission submission)
{
    var location = $"/api/host/v1/operations/{Uri.EscapeDataString(submission.Operation.OperationId)}";
    return Results.Accepted(location, submission);
}
