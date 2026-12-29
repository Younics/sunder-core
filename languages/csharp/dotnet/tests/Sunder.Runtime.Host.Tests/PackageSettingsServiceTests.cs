using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Infrastructure.Storage;
using Sunder.Runtime.Host.Services;
using Sunder.Sdk.Abstractions;
using Xunit;
using SdkSettingsFieldKind = Sunder.Sdk.Settings.PackageSettingsFieldKind;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class PackageSettingsServiceTests
{
    [Fact]
    public async Task CompanionSettings_OnlyTheDeclaredSettingsViewCanUseItsOwnNonSecretFields()
    {
        await using var fixture = new RuntimeRpcBrokerFixture.RpcFixture();
        var root = CreateTempDirectory();
        var settings = new PackageSettings(new JsonPackageKeyValueStore(Path.Combine(root, "settings.json")))
        {
            Schema = CreateCanonicalSchema(),
        };
        const string id = "caller.package";
        const string view = id + ".settings";
        var identity = new string('b', 64);
        var active = await fixture.PublishAsync(new RuntimeRpcBrokerFixture.TestHandler(), transform: package =>
            package.Descriptor.PackageId != id ? package : package with
            {
                Settings = settings, CanonicalSettingsSchema = CreateCanonicalSchema(),
                Source = package.Source with { ContentIdentity = identity },
            });
        var caller = active.Session.LoadedPackageMap[id];
        var browser = new SunderPackageTargetManifest
        {
            Role = "app", Rid = "browser-wasm", Kind = "browser",
            RequiredHostCapabilities = ["browser-bridge.v1", "settings.v1"],
            BrowserAccess = new([], ["apiKey", "endpoint", "model"]),
            Views = [new() { ViewId = view, ShowInHotbar = false }, new() { ViewId = id + ".main", ShowInHotbar = true }],
        };
        var rid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
        var source = caller.Source with
        {
            Manifest = new()
            {
                Targets = [browser, new()
                {
                    Role = "app", Rid = rid, Kind = "avalonia",
                    RequiredHostCapabilities = ["app-bridge.v1", "settings.v1", "settings-views.v1"],
                }],
            },
            AcquiredTargets = [new("app", rid)],
        };
        Assert.True(CompanionPackageSettings.CanOpen(source, browser, view));
        Assert.False(CompanionPackageSettings.CanOpen(source, new()
        {
            Views = browser.Views, RequiredHostCapabilities = browser.RequiredHostCapabilities,
        }, view));
        Assert.False(CompanionPackageSettings.CanOpen(source, browser, id + ".main"));
        Assert.False(CompanionPackageSettings.CanOpen(source with { AcquiredTargets = [] }, browser, view));
        Assert.False(CompanionPackageSettings.CanOpen(source with { AcquiredTargets = null }, browser, view));
        Assert.False(CompanionPackageSettings.CanOpen(source, new() { Views = browser.Views }, view));
        Assert.False(CompanionPackageSettings.CanOpen(source, new()
        {
            RequiredHostCapabilities = browser.RequiredHostCapabilities,
            BrowserAccess = browser.BrowserAccess,
            Views = [new() { ViewId = view, ShowInHotbar = true }],
        }, view));
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), fixture.Owner.Generation, id, caller.Descriptor.Version, identity);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var surface = new CompanionServiceSurface(Guid.NewGuid(), key, null, fixture.Broker, stop.Token,
            new(fixture.Owner.State, key, browser.BrowserAccess.Settings));
        var number = 0;
        async Task<string?> Call(string operation, object? arguments, bool denied = false, string? scope = null)
        {
            surface.Accept(new(surface.Id, "submit", ++number, JsonSerializer.SerializeToUtf8Bytes(new { operation, scope, arguments })));
            var result = await surface.TakeAsync(stop.Token);
            Assert.Equal((number, denied ? "failed" : "value"), (result.Call, result.Kind));
            if (denied) Assert.True(result.Data.IsEmpty);
            return result.Data.IsEmpty ? null : JsonElement.Parse(result.Data.Span).GetRawText();
        }

        try
        {
            var endpoint = new { key = "endpoint" };
            Assert.Equal("null", await Call("settings.stored", endpoint));
            Assert.Equal("\"https://default.test\"", await Call("settings.get", endpoint));
            await Call("settings.set", new { key = "endpoint", value = "updated" });
            Assert.Equal("updated", await settings.GetStoredValueAsync("endpoint"));
            await settings.SetValueAsync("endpoint", "native");
            Assert.Equal("\"native\"", await Call("settings.stored", endpoint));
            await Call("settings.set", new { key = "model", value = "invalid" }, true);
            await settings.SetValueAsync("enabled", "true");
            foreach (var operation in new[] { "settings.get", "settings.stored", "settings.delete" })
                await Call(operation, new { key = "enabled" }, true);
            await Call("settings.set", new { key = "enabled", value = "false" }, true);
            Assert.Equal("true", await settings.GetStoredValueAsync("enabled"));
            await Call("settings.get", new { key = "operational" }, true);
            await Call("settings.delete", new { key = "endpoint", packageId = "other" }, true);
            await Call("settings.delete", endpoint, true, "other");
            await Call("rpc.profile", null, true);
            await Call("state.get", endpoint, true);
            await Call("settings.get", new { key = "apiKey" }, true);
            await Call("settings.set", new { key = "apiKey", value = "unexpected" }, true);
            await Call("settings.delete", new { key = "apiKey" }, true);
            Assert.Equal("native", await settings.GetStoredValueAsync("endpoint"));
            await Call("settings.delete", endpoint);
            Assert.Null(await settings.GetStoredValueAsync("endpoint"));
            await fixture.PublishAsync(new RuntimeRpcBrokerFixture.TestHandler());
            await Call("settings.set", new { key = "endpoint", value = "late" }, true);
            Assert.Null(await settings.GetStoredValueAsync("endpoint"));
        }
        finally { surface.Retire(); }
    }

    [Fact]
    public async Task GetValuesAsync_ReturnsOnlyStoredSchemaSettingsAndSecretPresence()
    {
        var settings = new TestPackageSettings(new Dictionary<string, string> { ["endpoint"] = "https://example.test" });
        var package = CreateLoadedPackage(CreateSchema(), settings);
        await package.StateStore.SetValueAsync("operational", "opaque-state");
        await package.SecretsStore.SetSecretAsync("apiKey", "secret-value");

        var response = await new PackageSettingsService().GetValuesAsync(package);

        Assert.Equal("https://example.test", response.StoredValues["endpoint"]);
        Assert.DoesNotContain("operational", response.StoredValues.Keys);
        Assert.Equal(["apiKey"], response.StoredSecretKeys);
    }

    [Fact]
    public async Task SaveValuesAsync_WritesSettingsAndSecretsWithoutChangingState()
    {
        var settings = new TestPackageSettings(new Dictionary<string, string> { ["endpoint"] = "old" });
        var package = CreateLoadedPackage(CreateSchema(), settings);
        await package.StateStore.SetValueAsync("operational", "preserved");

        await new PackageSettingsService().SaveValuesAsync(
            package,
            new UpdatePackageSettingsRequest(new Dictionary<string, string?>
            {
                ["model"] = "small",
                ["apiKey"] = "new-secret",
            }));

        Assert.Null(await settings.GetStoredValueAsync("endpoint"));
        Assert.Equal("small", await settings.GetStoredValueAsync("model"));
        Assert.Equal("new-secret", await package.SecretsStore.GetSecretAsync("apiKey"));
        Assert.Equal("preserved", await package.StateStore.GetValueAsync("operational"));
    }

    [Fact]
    public async Task PerKeyOperations_RouteSecretSchemaFieldsToSecretStorage()
    {
        var settings = new TestPackageSettings();
        var package = CreateLoadedPackage(CreateSchema(), settings);
        var service = new PackageSettingsService();

        await service.SetValueAsync(package, "apiKey", "secret-value");

        Assert.Equal("secret-value", await package.SecretsStore.GetSecretAsync("apiKey"));
        Assert.Null(await settings.GetStoredValueAsync("apiKey"));
        var response = await service.GetValueAsync(package, "apiKey");
        Assert.True(response.IsStored);
        Assert.Null(response.StoredValue);
        Assert.Null(response.EffectiveValue);

        await service.DeleteValueAsync(package, "apiKey");
        Assert.Null(await package.SecretsStore.GetSecretAsync("apiKey"));
    }

    [Theory]
    [InlineData("unknown", "value")]
    [InlineData("enabled", "sometimes")]
    [InlineData("model", "undeclared")]
    public async Task SaveValuesAsync_RejectsUnknownOrInvalidValues(string key, string value)
    {
        var package = CreateLoadedPackage(CreateSchema(), new TestPackageSettings());

        await Assert.ThrowsAsync<RuntimeValidationException>(() =>
            new PackageSettingsService().SaveValuesAsync(
                package,
                new UpdatePackageSettingsRequest(new Dictionary<string, string?> { [key] = value })));

        Assert.Empty(await package.StateStore.ListKeysAsync());
    }

    [Fact]
    public async Task PackageSettings_DistinguishesStoredValueFromSchemaDefaultAndUsesSettingsFile()
    {
        var root = CreateTempDirectory();
        var settingsPath = Path.Combine(root, "settings.json");
        var settings = new PackageSettings(new JsonPackageKeyValueStore(settingsPath))
        {
            Schema = CreateSdkSchema(),
        };

        Assert.Null(await settings.GetStoredValueAsync("endpoint"));
        Assert.Equal("https://default.test", await settings.GetValueAsync("endpoint"));

        await settings.SetValueAsync("endpoint", "https://stored.test");

        Assert.Equal("https://stored.test", await settings.GetStoredValueAsync("endpoint"));
        Assert.True(File.Exists(settingsPath));
        Assert.False(File.Exists(Path.Combine(root, "state.json")));
        await Assert.ThrowsAsync<ArgumentException>(() => settings.SetValueAsync("apiKey", "secret"));
    }

    [Fact]
    public void SettingsSchemaProjection_UsesHostOwnedPackageMetadata()
    {
        var projected = PackageProtocolMapper.ToProtocolSettingsSchema(
            "host.package",
            "Host Package",
            CreateSdkSchema());

        Assert.NotNull(projected);
        Assert.Equal("host.package", projected.PackageId);
        Assert.Equal("Host Package", projected.PackageDisplayName);
    }

    [Fact]
    public void CanonicalSettingsField_RejectsInvalidKindAtConstruction()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Sunder.Sdk.Settings.PackageSettingsField(
            "invalid",
            "Invalid",
            (SdkSettingsFieldKind)int.MaxValue));
    }

    [Fact]
    public void CanonicalSettingsSchema_RejectsDuplicateIdsSecretDefaultsAndInvalidFields()
    {
        var text = new Sunder.Sdk.Settings.PackageSettingsField(
            "duplicate",
            "Text",
            SdkSettingsFieldKind.Text);
        Assert.Throws<ArgumentException>(() => new Sunder.Sdk.Settings.PackageSettingsSchema(
            null,
            [
                new Sunder.Sdk.Settings.PackageSettingsSection("first", "First", null, [text]),
                new Sunder.Sdk.Settings.PackageSettingsSection("second", "Second", null, [text]),
            ]));
        Assert.Throws<ArgumentException>(() => new Sunder.Sdk.Settings.PackageSettingsField(
            "secret",
            "Secret",
            SdkSettingsFieldKind.Secret,
            defaultValue: "must-not-persist"));
        Assert.Throws<ArgumentException>(() => new Sunder.Sdk.Settings.PackageSettingsField(
            "boolean",
            "Boolean",
            SdkSettingsFieldKind.Boolean,
            defaultValue: "sometimes"));
        Assert.Throws<ArgumentException>(() => new Sunder.Sdk.Settings.PackageSettingsField(
            "select",
            "Select",
            SdkSettingsFieldKind.Select,
            options: []));
    }

    [Fact]
    public async Task BulkSettings_PatchPreservesOmittedValuesWhileReplaceRemovesThem()
    {
        var settings = new TestPackageSettings(new Dictionary<string, string>
        {
            ["endpoint"] = "existing",
            ["model"] = "small",
        });
        var package = CreateLoadedPackage(CreateSchema(), settings);
        var service = new PackageSettingsService();

        await service.SaveValuesAsync(
            package,
            new UpdatePackageSettingsRequest(
                new Dictionary<string, string?> { ["enabled"] = "true" },
                PackageSettingsUpdateMode.Patch));

        Assert.Equal("existing", await settings.GetStoredValueAsync("endpoint"));
        Assert.Equal("small", await settings.GetStoredValueAsync("model"));

        await service.SaveValuesAsync(
            package,
            new UpdatePackageSettingsRequest(
                new Dictionary<string, string?> { ["enabled"] = "false" },
                PackageSettingsUpdateMode.Replace));

        Assert.Null(await settings.GetStoredValueAsync("endpoint"));
        Assert.Null(await settings.GetStoredValueAsync("model"));
        Assert.Equal("false", await settings.GetStoredValueAsync("enabled"));
    }

    [Fact]
    public async Task RequiredSecret_MustExistForReplaceAndCannotBeExplicitlyDeleted()
    {
        var package = CreateLoadedPackage(
            CreateSchema(requiredSecret: true),
            new TestPackageSettings(),
            requiredSecret: true);
        var service = new PackageSettingsService();

        await Assert.ThrowsAsync<RuntimeValidationException>(() => service.SaveValuesAsync(
            package,
            new UpdatePackageSettingsRequest(new Dictionary<string, string?>())));

        await package.SecretsStore.SetSecretAsync("apiKey", "existing-secret");
        await service.SaveValuesAsync(
            package,
            new UpdatePackageSettingsRequest(new Dictionary<string, string?>()));
        Assert.Equal("existing-secret", await package.SecretsStore.GetSecretAsync("apiKey"));

        await Assert.ThrowsAsync<RuntimeValidationException>(() => service.SaveValuesAsync(
            package,
            new UpdatePackageSettingsRequest(
                new Dictionary<string, string?> { ["apiKey"] = null },
                PackageSettingsUpdateMode.Patch)));
        await Assert.ThrowsAsync<RuntimeValidationException>(() =>
            service.DeleteValueAsync(package, "apiKey"));
        Assert.Equal("existing-secret", await package.SecretsStore.GetSecretAsync("apiKey"));
    }

    [Fact]
    public async Task BulkSettings_SecretCommitFailureRestoresPreviousSettingsDocument()
    {
        var root = CreateTempDirectory();
        var settings = new TestPackageSettings(new Dictionary<string, string> { ["endpoint"] = "old" });
        var secrets = new JsonPackageSecretsStore(
            Path.Combine(root, "secrets.json"),
            new SecretCommitFaultFileSystem(),
            null,
            new RestrictedFileMasterKeyProtection());
        var package = CreateLoadedPackage(CreateSchema(), settings, secretsStore: secrets);

        await Assert.ThrowsAsync<IOException>(() => new PackageSettingsService().SaveValuesAsync(
            package,
            new UpdatePackageSettingsRequest(new Dictionary<string, string?>
            {
                ["endpoint"] = "new",
                ["apiKey"] = "secret",
            })));

        Assert.Equal("old", await settings.GetStoredValueAsync("endpoint"));
        Assert.Null(await secrets.GetSecretAsync("apiKey"));
    }

    private static ActiveLoadedPackage CreateLoadedPackage(
        PackageSettingsSchemaDescriptor? schema,
        IPackageSettings settings,
        bool requiredSecret = false,
        JsonPackageSecretsStore? secretsStore = null)
    {
        var root = CreateTempDirectory();
        return new ActiveLoadedPackage(
            new ActivePackageDescriptor("test.package", "Test Package", "1.0.0", PackageHostRoles.Runtime, null, true, PackageReadinessState.Ready, []),
            new RuntimePackageSource("test.package", PackageSourceKind.Dev, root),
            schema,
            new JsonPackageKeyValueStore(Path.Combine(root, "state.json")),
            secretsStore ?? new JsonPackageSecretsStore(Path.Combine(root, "secrets.json")),
            new LocalPackageFileStore(Path.Combine(root, "files")),
            settings,
            new TestRuntimePackageWorker())
        {
            CanonicalSettingsSchema = CreateCanonicalSchema(requiredSecret),
        };
    }

    private static PackageSettingsSchemaDescriptor CreateSchema(bool requiredSecret = false)
        => new(
            "test.package",
            "Test Package",
            null,
            [new PackageSettingsSectionDescriptor(
                "general",
                "General",
                null,
                [
                    Field("endpoint", PackageSettingsFieldKind.Text, defaultValue: "https://default.test"),
                    Field("enabled", PackageSettingsFieldKind.Boolean),
                    Field("model", PackageSettingsFieldKind.Select, options: [new("small", "Small")]),
                    Field("apiKey", PackageSettingsFieldKind.Secret, isRequired: requiredSecret),
                ])]);

    private static PackageSettingsFieldDescriptor Field(
        string key,
        PackageSettingsFieldKind kind,
        string? defaultValue = null,
        bool isRequired = false,
        IReadOnlyList<PackageSettingsOptionDescriptor>? options = null)
        => new(key, key, kind, null, isRequired, null, defaultValue, options ?? []);

    private static Sunder.Sdk.Settings.PackageSettingsSchema CreateCanonicalSchema(bool requiredSecret = false)
        => new(
            null,
            [new Sunder.Sdk.Settings.PackageSettingsSection(
                "general",
                "General",
                null,
                [
                    new Sunder.Sdk.Settings.PackageSettingsField("endpoint", "Endpoint", SdkSettingsFieldKind.Text, defaultValue: "https://default.test"),
                    new Sunder.Sdk.Settings.PackageSettingsField("enabled", "Enabled", SdkSettingsFieldKind.Boolean),
                    new Sunder.Sdk.Settings.PackageSettingsField(
                        "model",
                        "Model",
                        SdkSettingsFieldKind.Select,
                        options: [new Sunder.Sdk.Settings.PackageSettingsOption("small", "Small")]),
                    new Sunder.Sdk.Settings.PackageSettingsField("apiKey", "API key", SdkSettingsFieldKind.Secret, isRequired: requiredSecret),
                ])]);

    private static Sunder.Sdk.Settings.PackageSettingsSchema CreateSdkSchema()
        => new(
            null,
            [new Sunder.Sdk.Settings.PackageSettingsSection(
                "general",
                "General",
                null,
                [
                    new Sunder.Sdk.Settings.PackageSettingsField("endpoint", "Endpoint", SdkSettingsFieldKind.Text, defaultValue: "https://default.test"),
                    new Sunder.Sdk.Settings.PackageSettingsField("apiKey", "API key", SdkSettingsFieldKind.Secret),
                ])]);

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "sunder-settings-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class TestPackageSettings(IReadOnlyDictionary<string, string>? initial = null) : IPackageSettingsDocument
    {
        private readonly Dictionary<string, string> _values = new(initial ?? new Dictionary<string, string>(), StringComparer.Ordinal);

        public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken = default)
            => GetStoredValueAsync(key, cancellationToken);

        public Task<string?> GetStoredValueAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);

        public Task SetValueAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task DeleteValueAsync(string key, CancellationToken cancellationToken = default)
        {
            _values.Remove(key);
            return Task.CompletedTask;
        }

        public Task ReplaceValuesAsync(
            IReadOnlyDictionary<string, string> values,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values.Clear();
            foreach (var pair in values)
            {
                _values[pair.Key] = pair.Value;
            }
            return Task.CompletedTask;
        }
    }

    private sealed class SecretCommitFaultFileSystem : AtomicFileSystem
    {
        internal override void BeforeCommit(StorageCommitPhase phase, string destinationPath)
        {
            if (phase == StorageCommitPhase.SecretDocument)
            {
                throw new IOException("Injected secret document commit failure.");
            }
        }
    }
}
