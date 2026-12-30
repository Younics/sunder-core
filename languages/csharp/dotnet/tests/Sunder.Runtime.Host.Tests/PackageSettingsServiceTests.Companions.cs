using System.Text.Json;
using Sunder.Companions;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Infrastructure.Storage;
using Sunder.Runtime.Host.Services;
using Xunit;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class PackageSettingsServiceTests
{
    private sealed class EditClock : TimeProvider
    {
        internal long Now;
        public override long GetTimestamp() => Now;
    }

    private sealed class FieldFileSystem : AtomicFileSystem
    {
        internal Action? BeforeReplace;
        internal override void BeforeCommit(StorageCommitPhase phase, string destinationPath)
        {
            if (phase == StorageCommitPhase.StateDocument) BeforeReplace?.Invoke();
        }
    }

    private sealed class FieldFixture : IAsyncDisposable
    {
        private readonly TemporaryDirectoryScope _root = TemporaryDirectoryScope.Create("companion-field");
        private readonly RuntimeRpcBrokerFixture.RpcFixture _fixture = new();
        private readonly CompanionManagement _management;
        internal readonly EditClock Clock = new();
        internal readonly FieldFileSystem Files = new();
        internal void StopRuntime() => _fixture.Owner.MarkShuttingDown();
        internal readonly Guid Channel = Guid.NewGuid();
        internal readonly PackageSettingsSchemaDescriptor Schema = CreateSchema();
        internal readonly InstalledPackageRecord Installed;
        internal readonly InstalledPackageStore Store;
        internal ActiveLoadedPackage Loaded = null!;
        internal RuntimeCompanionPackage Package => Assert.Single(CompanionPackageCatalog.Read(_fixture.Owner, 0).Packages);

        internal FieldFixture()
        {
            var paths = new RuntimePackagePaths(_root.GetPath("runtime"));
            var folder = paths.GetInstalledPackagePath(Schema.PackageId, "1.0.0");
            Store = new(paths);
            Installed = new(Schema.PackageId, "Test", null, "1.0.0", null, folder, Path.Combine(folder, SunderPackageFormat.ManifestPath),
                new string('b', 64), [new(SunderPackageFormat.ManifestPath, new string('a', 64), 1)], [], true,
                Clock.GetUtcNow(), InstalledPackageProvenanceRecord.LocalArchive(new string('c', 64)), [])
            {
                AcquiredTargets = [new("runtime", PackageTargetSelection.GetCurrentRuntimeIdentifier())],
            };
            var sessions = _fixture.Owner;
            var policy = new CompanionBrowserAccess(sessions, Store, null!, null!, null!);
            _management = new(sessions, null!, null!, null!, Clock, settings: new(sessions, Store, policy, Clock));
        }

        internal async Task PublishAsync(PackageSourceKind kind = PackageSourceKind.Installed)
        {
            await Store.WriteAsync([Installed]);
            var settings = new PackageSettings(new JsonPackageKeyValueStore(_root.GetPath("settings.json"), Files))
                { Schema = CreateCanonicalSchema() };
            var active = await _fixture.PublishAsync(new RuntimeRpcBrokerFixture.TestHandler(),
                callerPackageId: Schema.PackageId, callerSourceKind: kind, transform: p =>
                    p.Descriptor.PackageId != Schema.PackageId ? p : p with
                    {
                        Settings = settings, SettingsSchema = Schema, CanonicalSettingsSchema = CreateCanonicalSchema(),
                        Source = p.Source with
                        {
                            HostRoles = PackageHostRoles.Runtime, ContentIdentity = Installed.ContentIdentity,
                            RegistryPolicyContentIdentity = Installed.ContentIdentity, AcquiredTargets = InstalledPackageProjection.Keys(Installed),
                            ContentIndex = new(SunderPackageFormat.CurrentContentIndexVersion,
                                [new(SunderPackageFormat.ManifestPath, new string('a', 64), 1)]),
                        },
                    });
            Loaded = active.Session.LoadedPackageMap[Schema.PackageId];
            _fixture.Owner.MarkReady();
        }

        internal string Identity(string key)
            => CompanionSettingRules.Identity(Package, Schema.Sections.Single().Fields.Single(f => f.Key == key));
        internal Request List => new(_fixture.Owner.Stamp.RuntimeInstanceId, "settings")
            { SessionGeneration = _fixture.Owner.Generation };
        internal Request Read(string key) => List with { Operation = "setting", Id = Identity(key) };
        internal Task<Result> Call(Request? request, string? grants, Guid? channel = null, bool manage = false,
            CancellationToken token = default)
            => _management.ExchangeAsync(new(channel ?? Channel, manage, request)
                { WorkerSettings = grants, ManageStacks = manage }, token);
        public async ValueTask DisposeAsync()
        {
            _management.Dispose();
            await _fixture.DisposeAsync();
            _root.Dispose();
        }
    }

    [Fact]
    public void CompanionFields_GroupChangesUseAllVisibleEditorsAndHandleNewAmbiguity()
    {
        static SessionPackageDescriptor Package(string id, params string[] dependencies)
            => new(id, id, "1.0.0", PackageHostRoles.Runtime, null, true, PackageReadinessState.Ready,
                [], null, null, null, 0) { RequiredPackageIds = dependencies };
        var browser = new HashSet<string> { "root", "combined", "editor" };
        SessionPackageDescriptor[] packages =
        [
            Package("root"), Package("worker"), Package("child", "root"), Package("intermediate", "worker"),
            Package("combined", "root", "worker"), Package("editor", "intermediate"),
        ];
        Assert.Empty(CompanionWorkerSettings.GroupChanges(browser, ["editor"], packages));
        Assert.Equal([new("child", "root"), new("combined", null), new("editor", "worker")],
            CompanionWorkerSettings.GroupChanges(browser, ["child", "worker", "worker"], packages));
    }

    [Fact]
    public async Task CompanionFields_OnlyTheReviewedBuildAndDeclarationAreDiscoverable()
    {
        await using var f = new FieldFixture();
        await f.PublishAsync();
        var field = f.Schema.Sections.Single().Fields.Last();
        var grant = f.Identity(field.Key);
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(f.List, null, manage: true));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(f.List, grant + " " + grant));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(f.List with { Operation = "update-all" }, grant, manage: true));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(f.Read("endpoint"), grant));
        var visible = Assert.Single((await f.Call(f.List, grant)).Settings!.Fields);
        Assert.Equal(field.Key, visible.Key);
        Assert.Equal(grant, visible.Identity);
        foreach (var stale in new[]
        {
            CompanionSettingRules.Identity(f.Package with { PackageId = "some.other" }, field),
            CompanionSettingRules.Identity(f.Package with { Version = "1.0.1" }, field),
            CompanionSettingRules.Identity(f.Package with { SourceContentIdentity = new string('d', 64) }, field),
            CompanionSettingRules.Identity(f.Package, field with { Label = "Renamed" }),
            CompanionSettingRules.Identity(f.Package, field with { Kind = PackageSettingsFieldKind.Text }),
        }) Assert.Empty((await f.Call(f.List, stale)).Settings!.Fields);

        var read = f.Read(field.Key);
        await f.Store.WriteAsync([f.Installed with { IsEnabled = false }]);
        await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => f.Call(read, grant));
        await f.PublishAsync(PackageSourceKind.Dev);
        await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => f.Call(read, grant));
        Assert.Empty((await f.Call(f.List, grant)).Settings!.Fields);
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(read with { SessionGeneration = f.List.SessionGeneration }, grant));
    }

    [Fact]
    public async Task CompanionFields_UnsupportedStoredValuesDoNotExhaustEditSlots()
    {
        await using var f = new FieldFixture();
        await f.PublishAsync();
        var read = f.Read("endpoint");
        await f.Loaded.Settings.SetValueAsync("endpoint", new string('a', 2049));
        for (var i = 0; i < 32; i++)
            await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(read, read.Id, Guid.NewGuid()));
        await f.Loaded.Settings.SetValueAsync("endpoint", "replacement");
        var reply = await f.Call(read, read.Id);
        Assert.Equal("replacement", reply.Editor!.Value);
        Assert.NotNull(reply.Ticket);
    }

    [Fact]
    public async Task CompanionFields_SecretEntryHasNoReadbackAndRequiresOneLiveTicketOnTheSameConnection()
    {
        await using var f = new FieldFixture();
        await f.PublishAsync();
        var read = f.Read("apiKey");
        var grant = read.Id!;
        var result = await f.Call(read, grant);
        Assert.False(result.Editor!.Stored);
        const string marker = "fixture-only-credential";
        var save = read with { Operation = "setting-save", Ticket = result.Ticket, Answers = new([marker]) };
        Assert.DoesNotContain(marker, save.ToString());
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(save, grant, Guid.NewGuid()));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(save, f.Identity("enabled")));
        var reply = await f.Call(save, grant);
        Assert.Null(reply.Request.Answers);
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(reply));
        Assert.Equal(marker, await f.Loaded.SecretsStore.GetSecretAsync("apiKey"));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(save, grant));
        var current = await f.Call(read, grant);
        Assert.True(current.Editor!.Stored);
        Assert.Null(current.Editor.Value);
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(current));
        var clear = read with { Operation = "setting-clear", Ticket = current.Ticket };
        await f.Call(null, null);
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(clear, grant));
        var expired = clear with { Ticket = (await f.Call(read, grant)).Ticket };
        f.Clock.Now += 120 * f.Clock.TimestampFrequency;
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(expired, grant));
        var conflict = clear with { Ticket = (await f.Call(read, grant)).Ticket };
        await f.Loaded.SecretsStore.SetSecretAsync("apiKey", "second-fixture");
        await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => f.Call(conflict, grant));
        Assert.Equal("second-fixture", await f.Loaded.SecretsStore.GetSecretAsync("apiKey"));
        await f.Call(clear with { Ticket = (await f.Call(read, grant)).Ticket }, grant);
        Assert.Null(await f.Loaded.SecretsStore.GetSecretAsync("apiKey"));
    }

    [Fact]
    public async Task CompanionFields_RevocationCancellationAndExpiryFenceTheActualFileReplacement()
    {
        await using var f = new FieldFixture();
        await f.PublishAsync();
        var read = f.Read("enabled");
        var grant = read.Id!;
        async Task<Request> SaveAsync() => read with
        {
            Operation = "setting-save", Ticket = (await f.Call(read, grant)).Ticket, Answers = new(["true"]),
        };

        using var cancel = new CancellationTokenSource();
        f.Files.BeforeReplace = cancel.Cancel;
        var cancelled = await SaveAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Call(cancelled, grant, token: cancel.Token));
        Assert.Null(await f.Loaded.Settings.GetStoredValueAsync("enabled"));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(cancelled, grant));

        f.Files.BeforeReplace = () => f.Clock.Now += 120 * f.Clock.TimestampFrequency;
        var expired = await SaveAsync();
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(expired, grant));
        Assert.Null(await f.Loaded.Settings.GetStoredValueAsync("enabled"));

        f.Files.BeforeReplace = () => Assert.True(f.Call(null, null).IsCompletedSuccessfully);
        var retired = await SaveAsync();
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(retired, grant));
        Assert.Null(await f.Loaded.Settings.GetStoredValueAsync("enabled"));
        f.Files.BeforeReplace = null;
        await f.Call(await SaveAsync(), grant);
        Assert.Equal("true", await f.Loaded.Settings.GetStoredValueAsync("enabled"));
        f.Files.BeforeReplace = f.StopRuntime;
        var interrupted = (await SaveAsync()) with { Answers = new(["false"]) };
        await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => f.Call(interrupted, grant));
        Assert.Equal("true", await f.Loaded.Settings.GetStoredValueAsync("enabled"));
    }

    [Fact]
    public async Task CompanionFields_ValidatedSingleFieldEditsCannotOverwriteANewerDocumentOrFollowAReplacement()
    {
        await using var f = new FieldFixture();
        await f.PublishAsync();
        var read = f.Read("model");
        var grant = read.Id!;
        var save = read with { Operation = "setting-save", Ticket = (await f.Call(read, grant)).Ticket, Answers = new(["other"]) };
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(save, grant));
        save = save with { Answers = new(["small"]) };
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(save, grant));
        save = save with { Ticket = (await f.Call(read, grant)).Ticket };
        await f.Loaded.Settings.SetValueAsync("enabled", "true");
        await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => f.Call(save, grant));
        await f.Call(save with { Ticket = (await f.Call(read, grant)).Ticket }, grant);
        Assert.Equal("true", await f.Loaded.Settings.GetStoredValueAsync("enabled"));
        var current = await f.Call(read, grant);
        Assert.Equal("small", current.Editor!.Value);
        await f.PublishAsync();
        var stale = read with { Operation = "setting-clear", Ticket = current.Ticket };
        await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => f.Call(stale, grant));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => f.Call(stale with { SessionGeneration = f.List.SessionGeneration }, grant));
        Assert.Equal("small", await f.Loaded.Settings.GetStoredValueAsync("model"));
    }
}
