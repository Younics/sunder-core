using System.Text.Json;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Sdk.Stacks;
using Xunit;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RuntimeStackImportPlanTests
{
    [Fact]
    public async Task CompanionStacks_ExportAndSetupShareOneLibraryAndRetireEveryPlan()
    {
        var package = new TestContributor("one", actionId: "private-action", inputId: "private-input") { Installed = true };
        await using var fixture = await StackImportFixture.CreateAsync(package, new TestContributor("dev"));
        using var host = new StackHost(fixture);
        var other = Guid.NewGuid();
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("stack-library", stacks: false, packages: true));
        var export = await host.Export();
        Assert.Equal("review", export.State);
        Assert.Empty(await host.Library.ListAsync(default));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("confirm", export, packages: true));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("stack-confirm", export, connection: other));
        Assert.Equal("done", (await host.Send("stack-confirm", export)).State);
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("stack-confirm", export));
        var saved = Assert.Single(await host.Library.ListAsync(default));
        using var reopened = new RuntimeStackLibrary(fixture.Paths, fixture.Transfers);
        Assert.Equal(saved, await reopened.FindAsync(saved.Id, default));
        Assert.Equal(saved.Id, Assert.Single((await host.Send("stack-library", connection: other)).Items).Id);
        Assert.Equal(package.PackageId, Assert.Single((await host.Send("stack-entry", id: saved.Id)).Items).Id);
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("stack-packages", id: saved.Id));

        var review = await host.Setup();
        Assert.Contains("1. Import one", review.Description);
        Assert.DoesNotContain("private-", review.Description);
        Assert.Single(Directory.GetFiles(fixture.Paths.TransferRootPath));
        Assert.Equal(0, package.ImportCount);
        await host.Send("stack-discard", review);
        Assert.Empty(Directory.GetFiles(fixture.Paths.TransferRootPath));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("stack-confirm", review));
        var retired = await host.Setup();
        await host.Retire();
        Assert.Empty(Directory.GetFiles(fixture.Paths.TransferRootPath));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("stack-confirm", retired));
        var expired = await host.Setup();
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("stack-confirm", expired));
        Assert.Empty(Directory.GetFiles(fixture.Paths.TransferRootPath));
        var apply = await host.Setup();
        var result = await host.Send("stack-confirm", apply);
        Assert.Equal("done", result.State);
        Assert.Equal(1, package.ImportCount);
        Assert.Equal(["private-action"], package.LastSelectedActionIds);
        Assert.Equal(1, package.AppliedCount);
        await Assert.ThrowsAsync<RuntimeValidationException>(() => host.Send("stack-confirm", apply));
        var removed = await host.Setup();
        var removal = await host.Send("stack-remove", id: saved.Id, connection: other);
        Assert.Equal("done", (await host.Send("stack-confirm", removal, connection: other)).State);
        Assert.Equal("error", (await host.Send("stack-confirm", removed)).State);
        Assert.Equal(1, package.ImportCount);
        Assert.Empty(await reopened.ListAsync(default));
        Assert.Empty(Directory.GetFiles(fixture.Paths.TransferRootPath));
    }

    [Fact]
    public async Task CompanionStacks_ExportKeepsDetailIdsPrivateAndOverridesBothProviderDefaults()
    {
        var package = new TestContributor("one")
        {
            Installed = true,
            Details = [
                new("Choice", "private-first", DetailId: "private-first", DefaultSelected: false),
                new("Choice", "private-second", DetailId: "private-second"),
            ],
        };
        await using var fixture = await StackImportFixture.CreateAsync(package);
        using var host = new StackHost(fixture);
        var details = await host.Export();
        Assert.Equal("form", details.State);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(details));
        Assert.Equal(["0", "1"], details.Form!.Fields.Select(f => f.Initial));
        var review = await host.Send("stack-step", details, values: ["1", "0"]);
        Assert.Equal("review", review.State);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(review));
        Assert.Contains("Choice · Field 1", review.Description);
        Assert.DoesNotContain("Field 2", review.Description);
        Assert.Null(package.LastExport);
        Assert.Equal("done", (await host.Send("stack-confirm", review)).State);
        var submitted = Assert.IsType<StackExportRequest>(package.LastExport);
        Assert.True(submitted.IsDetailSelected("item", "private-first", false));
        Assert.False(submitted.IsDetailSelected("item", "private-second", true));
        package.Details = [new("One", "value", DetailId: "same"), new("Two", "value", DetailId: "SAME")];
        var form = await host.Send("stack-export");
        var invalid = await host.Send("stack-step", form, values: ["other.notes", "Other", "", "0", "1"]);
        Assert.Equal("error", invalid.State);
        Assert.Null(invalid.Ticket);
    }

    [Fact]
    public async Task CompanionStacks_NativeTransfersAreSingleUseAndStaleSelectionsCannotRemoveAReplacement()
    {
        await using var fixture = await StackImportFixture.CreateAsync(new TestContributor("one") { Installed = true });
        using var host = new StackHost(fixture);
        var local = new StackLibraryOperations(host.Library, fixture.Transfers, fixture.Owner);
        var instance = (await local.ListAsync(default)).RuntimeInstanceId;
        var generation = fixture.Owner.Generation;
        var preview = await fixture.PreviewAsync(["one-fragment"]);
        fixture.Service.DiscardPlan(preview.PlanId!);
        var archive = await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(fixture.Paths.RootPath, "*.sunderstack")));
        async Task<RuntimeStackLibrarySave> Upload(byte[] data)
        {
            await using var stream = new MemoryStream(data);
            var upload = await fixture.Transfers.CreateUploadAsync(RuntimeUploadKind.Stack, stream, data.Length, null, null,
                "application/vnd.sunder.stack", generation, default);
            return new(instance, "test.stack", upload.UploadId, upload.ContentHash);
        }
        var malformed = await Upload([1, 2, 3]);
        await Assert.ThrowsAsync<RuntimeConflictException>(() => local.SaveAsync(malformed, default));
        var badHash = await Upload(archive);
        await Assert.ThrowsAsync<RuntimeConflictException>(() => local.SaveAsync(badHash with { Sha256 = new('b', 64) }, default));
        var wrongId = await Upload(archive);
        await Assert.ThrowsAsync<RuntimeConflictException>(() => local.SaveAsync(wrongId with { Id = "other.stack" }, default));
        Assert.Empty((await local.ListAsync(default)).Items);
        var request = await Upload(archive);
        var added = await local.SaveAsync(request, default);
        await Assert.ThrowsAsync<RuntimeConflictException>(() => local.SaveAsync(request, default));
        Assert.Equal(added, Assert.Single((await local.ListAsync(default)).Items));
        Assert.Equal(added.Id, Assert.Single((await host.Send("stack-library")).Items).Id);
        var selection = new RuntimeStackLibrarySelection(instance, added.Id, added.Revision);
        await Assert.ThrowsAsync<RuntimeConflictException>(() => local.OpenAsync(selection with { RuntimeInstanceId = Guid.NewGuid() }, default));
        var copy = await local.OpenAsync(selection, default);
        var lease = Assert.IsType<RuntimeUploadLease>(fixture.Transfers.AcquireDownload(copy.DownloadId, generation));
        Assert.Equal(archive, await File.ReadAllBytesAsync(lease.FilePath));
        fixture.Transfers.ReleaseUpload(lease);
        Assert.Null(fixture.Transfers.AcquireDownload(copy.DownloadId, generation));
        var review = await host.Send("stack-remove", id: added.Id);
        Assert.Equal(added, await local.RemoveAsync(selection, default));
        var replaced = await local.SaveAsync(await Upload(archive), default);
        Assert.NotEqual(added.Revision, replaced.Revision);
        Assert.Equal("error", (await host.Send("stack-confirm", review)).State);
        await Assert.ThrowsAsync<RuntimeConflictException>(() => local.RemoveAsync(selection, default));
        Assert.Equal(replaced, Assert.Single((await local.ListAsync(default)).Items));
        var path = Assert.Single(Directory.GetFiles(fixture.Paths.CatalogRootPath, "*.sunderstack", SearchOption.AllDirectories));
        archive[^1] ^= 1;
        await File.WriteAllBytesAsync(path, archive);
        await Assert.ThrowsAsync<RuntimeValidationException>(() =>
            local.OpenAsync(selection with { Revision = replaced.Revision }, default));
        Assert.Equal("error", (await host.Send("stack-import", id: added.Id)).State);
        Assert.Empty(Directory.GetFiles(fixture.Paths.TransferRootPath));
    }

    [Fact]
    public async Task CompanionStacks_LocalOnlyContributorsRemainPrivateEvenWithBothGrants()
    {
        var package = new TestContributor("private") { Installed = true, Paired = false, ItemName = "Private configuration" };
        await using var fixture = await StackImportFixture.CreateAsync(package);
        using var host = new StackHost(fixture);
        var scope = CompanionPackageCatalog.StackScope(fixture.Owner);
        Assert.Contains(package.PackageId, scope.Packages);
        Assert.Empty(scope.Providers);
        Assert.Single((await fixture.ExportService.ListItemsAsync(default)).Items);
        var form = await host.Send("stack-export", packages: true);
        Assert.Equal(4, form.Form!.Fields.Count);
        Assert.DoesNotContain(package.ItemName, JsonSerializer.Serialize(form));
        var preview = await fixture.PreviewAsync(["private-fragment"]);
        Assert.True(preview.Success);
        fixture.Service.DiscardPlan(preview.PlanId!);
        await using var stream = File.OpenRead(Assert.Single(Directory.GetFiles(fixture.Paths.RootPath, "*.sunderstack")));
        var upload = await fixture.Transfers.CreateUploadAsync(RuntimeUploadKind.Stack, stream, stream.Length, null, null,
            "application/vnd.sunder.stack", fixture.Owner.Generation, default);
        var library = new StackLibraryOperations(host.Library, fixture.Transfers, fixture.Owner);
        await library.SaveAsync(new(fixture.Owner.Stamp.RuntimeInstanceId, "test.stack", upload.UploadId, upload.ContentHash), default);
        var fragments = await host.Send("stack-import", id: "test.stack", packages: true);
        var refused = await host.Send("stack-step", fragments, values: ["1"], packages: true);
        Assert.Equal("error", refused.State);
        Assert.Null(refused.Ticket);
        Assert.Equal(0, package.ImportCount);
    }

    [Fact]
    public async Task CompanionStacks_ReportsPartialChangesWithoutLeakingContributorResults()
    {
        var good = new TestContributor("alpha") { Installed = true };
        var bad = new TestContributor("beta", succeeds: false) { Installed = true };
        await using var fixture = await StackImportFixture.CreateAsync(good, bad);
        using var host = new StackHost(fixture);
        var preview = await fixture.PreviewAsync(["alpha-fragment", "beta-fragment"]);
        fixture.Service.DiscardPlan(preview.PlanId!);
        await using var stream = File.OpenRead(Assert.Single(Directory.GetFiles(fixture.Paths.RootPath, "*.sunderstack")));
        var upload = await fixture.Transfers.CreateUploadAsync(RuntimeUploadKind.Stack, stream, stream.Length, null, null,
            "application/vnd.sunder.stack", fixture.Owner.Generation, default);
        var library = new StackLibraryOperations(host.Library, fixture.Transfers, fixture.Owner);
        await library.SaveAsync(new(fixture.Owner.Stamp.RuntimeInstanceId, "test.stack", upload.UploadId, upload.ContentHash), default);
        var fragments = await host.Send("stack-import", id: "test.stack");
        var options = await host.Send("stack-step", fragments, values: ["1", "1"]);
        var review = await host.Send("stack-step", options, values: ["1", "1", "preview-bound", "preview-bound"]);
        Assert.Equal("review", review.State);
        var result = await host.Send("stack-confirm", review);
        Assert.Equal("error", result.State);
        Assert.Contains("Some changes were applied", result.Description);
        Assert.DoesNotContain("Contributor failed", result.Description);
        Assert.Equal(1, good.AppliedCount);
        Assert.Equal(0, bad.AppliedCount);
    }

    [Fact]
    public async Task CompanionStacks_RejectConcurrentEditsWithinTheSameGeneration()
    {
        var package = new TestContributor("one") { Installed = true };
        await using var fixture = await StackImportFixture.CreateAsync(package);
        using var host = new StackHost(fixture);
        var export = await host.Export();
        package.DuringExport = () => package.ItemName = "Edited during export";
        Assert.Equal("error", (await host.Send("stack-confirm", export)).State);
        Assert.Empty(await host.Library.ListAsync(default));
        package.DuringExport = null;
        Assert.Equal("done", (await host.Send("stack-confirm", await host.Export())).State);
        var setup = await host.Setup();
        package.ActionKind = StackImportActionKind.Update;
        Assert.Equal("error", (await host.Send("stack-confirm", setup)).State);
        Assert.Equal(0, package.ImportCount);
        Assert.Empty(Directory.GetFiles(fixture.Paths.TransferRootPath));
        Assert.Equal("done", (await host.Send("stack-confirm", await host.Setup())).State);
        Assert.Equal(1, package.ImportCount);
    }

    [Fact]
    public async Task CompanionStacks_RejectChangedExportGenerationAndInputDependentReviews()
    {
        var package = new TestContributor("one") { Installed = true, EchoInput = true };
        await using var fixture = await StackImportFixture.CreateAsync(package);
        using var host = new StackHost(fixture);
        var export = await host.Export();
        package.ItemName = "Replaced";
        Assert.Equal("error", (await host.Send("stack-confirm", export)).State);
        Assert.Empty(await host.Library.ListAsync(default));
        export = await host.Export();
        await fixture.PublishSessionAsync(package);
        Assert.Equal("error", (await host.Send("stack-confirm", export)).State);
        Assert.Equal("done", (await host.Send("stack-confirm", await host.Export())).State);
        var error = await host.Setup();
        Assert.Equal("error", error.State);
        Assert.Null(error.Ticket);
        Assert.Empty(Directory.GetFiles(fixture.Paths.TransferRootPath));
        Assert.Equal(0, package.ImportCount);
    }

    private sealed class StackHost : IDisposable
    {
        private readonly Guid _connection = Guid.NewGuid();
        private readonly Guid _instance;
        private readonly CompanionManagement _management;
        public RuntimeStackLibrary Library { get; }

        public StackHost(StackImportFixture fixture)
        {
            var owner = fixture.Owner;
            owner.MarkReady();
            _instance = owner.Stamp.RuntimeInstanceId;
            Library = new(fixture.Paths, fixture.Transfers);
            var setup = new CompanionStackSetup(owner, Library, fixture.Transfers, fixture.Service, fixture.ExportService);
            var stacks = new CompanionStacks(owner, null!, new(null), fixture.Transfers, Library, null!, setup);
            _management = new(owner, null!, null!, stacks, fixture.Clock);
        }

        public async Task<Result> Send(string operation, Result? from = null, string? id = null,
            string[]? values = null, Guid? connection = null, bool stacks = true, bool packages = false)
        {
            var request = new Request(_instance, operation, id, Ticket: from?.Ticket)
                { Answers = values is null ? null : new(values) };
            while (true)
            {
                var result = await _management.ExchangeAsync(new(connection ?? _connection, packages, request)
                    { ManageStacks = stacks }, default);
                Assert.Equal(request with { Answers = null }, result.Request);
                var json = JsonSerializer.Serialize(result);
                Assert.DoesNotContain("preview-bound", json);
                Assert.DoesNotContain("test.package.dev", json);
                if (result.State != "working") return result;
                request = new(_instance, "stack-status", Ticket: result.Ticket);
            }
        }

        public async Task<Result> Export()
        {
            var form = await Send("stack-export");
            Assert.Equal("form", form.State);
            Assert.Equal(5, form.Form!.Fields.Count);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send("stack-confirm", form));
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send("stack-step", form, values: ["0"]));
            return await Send("stack-step", form, values: ["team.notes", "Team notes", "", "0", "1"]);
        }

        public async Task<Result> Setup()
        {
            var fragments = await Send("stack-import", id: "team.notes");
            Assert.Equal("form", fragments.State);
            var actions = await Send("stack-step", fragments, values: ["1"]);
            Assert.Equal("form", actions.State);
            Assert.Equal(["option", "secret"], actions.Form!.Fields.Select(f => f.Kind));
            Assert.DoesNotContain("private-", JsonSerializer.Serialize(actions.Form));
            Assert.Empty(actions.Form.Fields[1].Initial);
            await Assert.ThrowsAsync<RuntimeValidationException>(() => Send("stack-step", fragments, values: ["1"]));
            return await Send("stack-step", actions, values: ["1", "preview-bound"]);
        }

        public Task Retire() => _management.ExchangeAsync(new(_connection, false, null), default);

        public void Dispose()
        {
            _management.Dispose();
            Library.Dispose();
        }
    }
}
