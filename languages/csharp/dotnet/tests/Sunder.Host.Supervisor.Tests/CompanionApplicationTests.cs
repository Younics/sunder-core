using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Host.Supervisor.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Application_ManagementUsesOnlyLocalGrantAndRetiresItsChannel(bool granted)
    {
        var worker = new Worker();
        var instance = worker.Snapshot.RuntimeInstanceId;
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(management: true));
        Guid? channel = null;
        var retired = false;
        worker.Handle = async (request, token) =>
        {
            Assert.Equal("/api/v1/packages/companion/manage", request.RequestUri!.AbsolutePath);
            var call = Assert.IsType<RuntimeCompanionManagementCall>(
                await request.Content!.ReadFromJsonAsync<RuntimeCompanionManagementCall>(token));
            Assert.NotEqual(Guid.Empty, call.ConnectionId);
            Assert.Equal(channel ??= call.ConnectionId, call.ConnectionId);
            if (call.Request is null)
            {
                retired = true;
                return Json(new RuntimeCompanionManagementResult(new(instance, "retire"), "done", "", "", []));
            }
            Assert.Equal(granted, call.ManagePackages);
            if (call.Request.Operation == "installed")
                return Json(new RuntimeCompanionManagementResult(call.Request, "page", "Installed", "", [], ManagePackages: granted));
            Assert.True(granted);
            return Json(new RuntimeCompanionManagementResult(call.Request, "review", "Remove", "Remove example.agent", [], Ticket: Guid.NewGuid(), ManagePackages: true));
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            Assert.Equal(granted, (await client.ManageAsync(new(instance, "installed"), Token)).ManagePackages);
            var remove = new RuntimeCompanionManagementRequest(instance, "uninstall", "example.agent", "1.0.0");
            await Assert.ThrowsAsync<InvalidDataException>(() => client.ManageAsync(remove with { Id = "../" }, Token));
            await Assert.ThrowsAsync<InvalidDataException>(() => client.ManageAsync(new(instance, "retire"), Token));
            if (granted) Assert.Equal("review", (await client.ManageAsync(remove, Token)).State);
            else Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ManageAsync(remove, Token))).Code);
        }, granted);
        Assert.Equal(granted, retired);
    }

    [Fact]
    public async Task Application_WorkerSettingsCheckHostAndWorkerSupportAndStripAnswers()
    {
        var worker = new Worker();
        var supported = false;
        var grant = new string('c', 64);
        var calls = 0;
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(management: true, fields: supported));
        var save = new RuntimeCompanionManagementRequest(worker.Snapshot.RuntimeInstanceId, "setting-save", grant, Ticket: Guid.NewGuid())
            { SessionGeneration = 1, Answers = new(["test-only-value"]) };
        worker.Handle = async (request, token) =>
        {
            var call = Assert.IsType<RuntimeCompanionManagementCall>(
                await request.Content!.ReadFromJsonAsync<RuntimeCompanionManagementCall>(token));
            if (call.Request is null)
                return Json(new RuntimeCompanionManagementResult(new(save.RuntimeInstanceId, "retire"), "done", "", "", []));
            calls++;
            Assert.Equal(grant, call.WorkerSettings);
            Assert.False(call.ManagePackages || call.ManageStacks);
            Assert.Equal("test-only-value", Assert.Single(call.Request.Answers!.Values));
            return Json(new RuntimeCompanionManagementResult(call.Request with { Answers = null }, "done", "Saved", "", []));
        };
        async Task Denied(CompanionApplicationClient client, RuntimeCompanionManagementRequest request)
            => Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ManageAsync(request, Token))).Code);
        await WithApplicationAsync(worker, (client, _) => Denied(client, save), manage: true, stacks: true);
        await WithApplicationAsync(worker, (client, _) => Denied(client, save), fields: grant);
        supported = true;
        await WithApplicationAsync(worker, async (client, _) =>
        {
            await Denied(client, save with { Id = new string('d', 64) });
            await Assert.ThrowsAsync<InvalidDataException>(() => client.ManageAsync(save with { SessionGeneration = null }, Token));
            await Assert.ThrowsAsync<InvalidDataException>(() => client.ManageAsync(save with { Answers = new(["one", "two"]) }, Token));
            Assert.Null((await client.ManageAsync(save, Token)).Request.Answers);
        }, fields: grant);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Application_StackAuthorityIsSeparateAndAnswersNeverReturn()
    {
        var worker = new Worker();
        var instance = worker.Snapshot.RuntimeInstanceId;
        var calls = 0;
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(management: true, stacks: true));
        worker.Handle = async (request, token) =>
        {
            var call = Assert.IsType<RuntimeCompanionManagementCall>(
                await request.Content!.ReadFromJsonAsync<RuntimeCompanionManagementCall>(token));
            if (call.Request is null)
                return Json(new RuntimeCompanionManagementResult(new(instance, "retire"), "done", "", "", []));
            calls++;
            Assert.True(call.ManageStacks);
            Assert.False(call.ManagePackages);
            Assert.Equal("private-marker", Assert.Single(call.Request.Answers!.Values));
            return Json(new RuntimeCompanionManagementResult(call.Request with { Answers = null },
                "review", "Import", "Review setup", [], Ticket: Guid.NewGuid()) { ManageStacks = true });
        };
        var step = new RuntimeCompanionManagementRequest(instance, "stack-step", Ticket: Guid.NewGuid())
            { Answers = new(["private-marker"]) };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ManageAsync(step, Token))).Code);
        }, manage: true);
        await WithApplicationAsync(worker, async (client, _) =>
        {
            foreach (var request in new RuntimeCompanionManagementRequest[]
                     { new(instance, "stack-packages", "test.stack"), new(instance, "update-all") })
                Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                    client.ManageAsync(request, Token))).Code);
            Assert.Null((await client.ManageAsync(step, Token)).Request.Answers);
        }, stacks: true);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Application_CancelsOneRequestAndRevocationDrainsAllRemainingCalls()
    {
        var worker = new Worker();
        var atCapacity = Signal();
        var cancelled = Signal();
        var pending = 0;
        var stopped = 0;
        worker.Handle = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/shell/navigation") return Json(worker.Snapshot);
            Assert.Equal("/api/v1/runtime-events/stream?after=7", request.RequestUri.PathAndQuery);
            if (Interlocked.Increment(ref pending) == CompanionMessage.MaxCalls) atCapacity.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException();
            }
            finally
            {
                Interlocked.Increment(ref stopped);
                cancelled.TrySetResult();
            }
        };
        await WithApplicationAsync(worker, async (client, revoke) =>
        {
            using var one = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var first = client.WaitPackagesAsync(worker.Packages, one.Token);
            var others = Enumerable.Range(1, CompanionMessage.MaxCalls - 1)
                .Select(_ => client.WaitNavigationAsync(worker.Snapshot, Token)).ToArray();
            await atCapacity.Task.WaitAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadNavigationAsync(Token));
            await one.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await cancelled.Task.WaitAsync(Token);
            Assert.Equal(1, Volatile.Read(ref stopped));
            Assert.All(others, task => Assert.False(task.IsCompleted));
            Assert.Equal(worker.Snapshot, await client.ReadNavigationAsync(Token));
            await revoke();
            foreach (var task in others) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(client.Lifetime.IsCancellationRequested);
            Assert.False(Token.IsCancellationRequested);
        });
        Assert.Equal(CompanionMessage.MaxCalls, stopped);
        Assert.Equal(1, worker.Handshakes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Application_WorkerChangeFencesDispatchAndCompletion(bool duringHandshake)
    {
        var worker = new Worker();
        var reached = Signal();
        var release = Signal();
        var dispatched = 0;
        worker.Handle = async (request, token) =>
        {
            Interlocked.Increment(ref dispatched);
            reached.TrySetResult();
            await release.Task.WaitAsync(token);
            return Json(new RuntimeShellNavigationCommit(Guid.NewGuid(), 1, worker.Snapshot));
        };
        if (duringHandshake)
            worker.Negotiate = async token =>
            {
                reached.TrySetResult();
                await release.Task.WaitAsync(token);
                return worker.Handshake();
            };

        await WithApplicationAsync(worker, async (client, _) =>
        {
            var write = client.UpdateNavigationAsync(worker.Update, Token);
            await reached.Task.WaitAsync(Token);
            worker.ChangeEpoch();
            release.SetResult();
            var error = await Assert.ThrowsAsync<CompanionRequestException>(() => write);
            Assert.Equal(CompanionMessage.Stale, error.Code);
            Assert.Equal(CompanionMessage.Stale,
                (await Assert.ThrowsAsync<CompanionRequestException>(() => client.ReadNavigationAsync(Token))).Code);
        });
        Assert.Equal(duringHandshake ? 0 : 1, dispatched);
        Assert.Equal(1, worker.Handshakes);
    }

    [Fact]
    public async Task Application_RejectsWrongInstanceBeforeDispatchAndUnrelatedReceiptsAfterwards()
    {
        var worker = new Worker();
        var edit = worker.Update;
        var dispatched = 0;
        worker.Handle = (_, _) =>
        {
            Interlocked.Increment(ref dispatched);
            var current = worker.Snapshot with { Revision = 1, LastMutationId = edit.MutationId };
            return Task.FromResult(Json(new RuntimeShellNavigationCommit(Guid.NewGuid(), 1, current)));
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            var stale = edit with { RuntimeInstanceId = Guid.NewGuid() };
            var error = await Assert.ThrowsAsync<CompanionRequestException>(() => client.UpdateNavigationAsync(stale, Token));
            Assert.Equal(CompanionMessage.Stale, error.Code);
            Assert.Equal(0, Volatile.Read(ref dispatched));
            await Assert.ThrowsAsync<InvalidDataException>(() => client.UpdateNavigationAsync(edit, Token));
            Assert.True(client.Lifetime.IsCancellationRequested);
            Assert.True(client.Rejected);
        });
        Assert.Equal(1, dispatched);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Application_PackageWaitProjectsFreshPagesAndRejectsUnrelatedOrMalformedResults(bool desktop)
    {
        var worker = new Worker();
        var page = worker.Packages;
        var reads = 0;
        worker.Handle = (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(desktop, request.Headers.TryGetValues(CompanionPackageRules.DesktopHeader, out var scope));
            if (desktop) Assert.Equal("1", Assert.Single(scope!));
            if (request.RequestUri!.AbsolutePath == "/api/v1/runtime-events/stream")
            {
                Assert.Equal("?after=7", request.RequestUri.Query);
                var unrelated = new RuntimeEventDescriptor(page.RuntimeInstanceId, 8, DateTimeOffset.UtcNow,
                    RuntimeEventKind.ShellNavigationChanged, 1, RuntimeOperationPhase.Idle, RuntimeBootstrapState.Ready,
                    ["private-package"], Message: "private-diagnostic");
                var activity = unrelated with { SequenceId = 9, Kind = RuntimeEventKind.OperationPhaseChanged };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"data: {JsonSerializer.Serialize(unrelated)}\n\ndata: {JsonSerializer.Serialize(activity)}\n\n"),
                });
            }
            Assert.Equal("/api/v1/packages/companion/1", request.RequestUri.PathAndQuery);
            Interlocked.Increment(ref reads);
            return Task.FromResult(Json(page));
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            var wrong = await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadPackagesAsync(Guid.NewGuid(), 1, Token));
            Assert.Equal(CompanionMessage.Stale, wrong.Code);
            Assert.Equal(0, reads);
            var initial = await client.ReadPackagesAsync(page.RuntimeInstanceId, 1, Token);
            Assert.Equal(1, initial.Page);
            Assert.Equal(Assert.Single(page.Packages), Assert.Single(initial.Packages));
            page = new(page.RuntimeInstanceId, 2, 9, RuntimeBootstrapState.Ready, true, 0, 0, []);
            var changed = await client.WaitPackagesAsync(initial, Token);
            Assert.True(changed.PackageOperationActive);
            Assert.Equal(9, changed.SequenceId);
            Assert.Empty(changed.Packages);
            Assert.Equal(0, changed.Page);
            page = worker.Packages with { TotalPackages = 12 };
            var invalid = await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadPackagesAsync(page.RuntimeInstanceId, 1, Token));
            Assert.Equal(CompanionMessage.Unavailable, invalid.Code);
            Assert.Equal(3, reads);
        }, desktop: desktop);
    }

    [Fact]
    public async Task Application_MenuBindsViewsAndIconRangesToTheRequestedPage()
    {
        var worker = new Worker();
        var menu = new RuntimeCompanionMenuRequest(worker.Snapshot.RuntimeInstanceId, 1, 0);
        var package = Assert.Single(worker.Packages.Packages) with { HasBrowserPresentation = true };
        var view = new RuntimeBrowserView("studio.last.home", "Home");
        var row = new RuntimeCompanionMenuItem(package, view, true, new('a', 64), RuntimeBrowserChunk.MaxBytes);
        var bytes = new byte[row.IconBytes];
        var change = false;
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(menu: true));
        worker.Handle = async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v1/packages/companion/menu", request.RequestUri!.PathAndQuery);
            var input = await request.Content!.ReadFromJsonAsync<RuntimeCompanionMenuRequest>(token);
            Assert.NotNull(input);
            if (input.IconSha256 is null)
                return Json(new RuntimeCompanionMenuPage(input, 1, [row], default));
            Assert.Equal(row.IconSha256, input.IconSha256);
            return Json(new RuntimeCompanionMenuPage(change ? input with { Page = 1 } : input, 0, [], bytes));
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            Assert.Equal(CompanionMessage.Stale, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadMenuAsync(menu with { RuntimeInstanceId = Guid.NewGuid() }, Token))).Code);
            Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadMenuAsync(menu with { IncludeSettingsGroups = true }, Token))).Code);
            Assert.Equal(row, Assert.Single((await client.ReadMenuAsync(menu, Token)).Items));
            var icon = menu with { IconSha256 = row.IconSha256 };
            Assert.Equal(bytes, (await client.ReadMenuAsync(icon, Token)).Icon.ToArray());
            change = true;
            Assert.Equal(CompanionMessage.Unavailable, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadMenuAsync(icon, Token))).Code);
        });
    }

    [Fact]
    public async Task Application_SettingsGroupsRequireAnExplicitRequestAndAPrivateEditor()
    {
        var worker = new Worker();
        var request = new RuntimeCompanionMenuRequest(worker.Snapshot.RuntimeInstanceId, 1, 0);
        var grouped = request with { IncludeSettingsGroups = true };
        var package = Assert.Single(worker.Packages.Packages) with { HasBrowserPresentation = true };
        var row = new RuntimeCompanionMenuItem(package,
            new(package.PackageId + ".settings", "Settings", ShowInHotbar: false), false);
        var child = row with { SettingsParentId = "example.parent" };
        var original = new RuntimeCompanionMenuPage(request, 1, [row], default);
        var json = JsonSerializer.Serialize(original, CompanionJson.Strict.RuntimeCompanionMenuPage);
        Assert.DoesNotContain("includeSettingsGroups", json);
        Assert.DoesNotContain("settingsParentId", json);
        Assert.False(CompanionMenuRules.Valid(grouped with { IconSha256 = new('a', 64) }));
        Assert.False(CompanionMenuRules.Matches(request, new(request, 1, [child], default)));
        Assert.False(CompanionMenuRules.Matches(grouped, new(grouped, 1, [child with { SettingsParentId = "../parent" }], default)));
        Assert.False(CompanionMenuRules.Matches(grouped, new(grouped, 1, [child with { SettingsParentId = package.PackageId }], default)));
        Assert.False(CompanionMenuRules.Matches(grouped, new(grouped, 1, [child with { View = new(package.PackageId + ".home", "Home") }], default)));

        worker.Negotiate = _ => Task.FromResult(worker.Handshake(menu: true, groups: true));
        worker.Handle = async (http, token) =>
        {
            var menu = await http.Content!.ReadFromJsonAsync<RuntimeCompanionMenuRequest>(token);
            Assert.NotNull(menu);
            return Json(new RuntimeCompanionMenuPage(menu, 1, [child], default));
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            Assert.Equal(child, Assert.Single((await client.ReadMenuAsync(grouped, Token)).Items));
            Assert.Equal(CompanionMessage.Unavailable, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadMenuAsync(request, Token))).Code);
        });
    }

    [Fact]
    public void Application_FullSettingsPageFitsTheExistingMessageLimit()
    {
        var request = new RuntimeCompanionMenuRequest(Guid.NewGuid(), long.MaxValue, 0) { IncludeSettingsGroups = true };
        var name = new string('漢', RuntimeCompanionPackagePage.MaxNameLength);
        var id = new string('a', RuntimeCompanionPackagePage.MaxIdLength - ".settings".Length);
        var rows = Enumerable.Range(0, RuntimeCompanionMenuPage.PageSize).Select(i =>
        {
            var package = new RuntimeCompanionPackage(id[..^1] + i, name, new('v', RuntimeCompanionPackagePage.MaxVersionLength),
                new('a', 64), PackageReadinessState.Ready, true, true);
            return new RuntimeCompanionMenuItem(package, new(package.PackageId + ".settings", name, "rightBottom", false), false)
                { SettingsParentId = new('p', RuntimeCompanionPackagePage.MaxIdLength) };
        }).ToArray();
        var page = new RuntimeCompanionMenuPage(request, 4096, rows, default);
        Assert.True(CompanionMenuRules.Matches(request, page));
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(page, CompanionJson.Strict.RuntimeCompanionMenuPage).Length,
            1, CompanionMessage.MaxBytes);
    }

    [Fact]
    public void Application_WorkerEditorBoundsIncludeEscapedChoicesDefaultsAndStoredText()
    {
        var request = new RuntimeCompanionManagementRequest(Guid.NewGuid(), "setting", new string('a', 64))
            { SessionGeneration = long.MaxValue };
        var label = new string('漢', 128);
        var text = new string('漢', 2048);
        var field = new PackageSettingsFieldDescriptor(new('k', 128), label, PackageSettingsFieldKind.Text,
            new('漢', 512), true, label, text, []);
        var reply = new RuntimeCompanionManagementResult(request, "setting", "Edit setting", "", [],
            Ticket: Guid.NewGuid(), ManagePackages: true) { ManageStacks = true, Editor = new(field, true, text) };
        Assert.True(CompanionManagementRules.Matches(request, reply));
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(reply, CompanionJson.Strict.RuntimeCompanionManagementResult).Length,
            1, CompanionMessage.MaxBytes);
        var choices = Enumerable.Range(0, 64).Select(i => new PackageSettingsOptionDescriptor(i.ToString(), label)).ToArray();
        var select = new PackageSettingsFieldDescriptor("option", label, PackageSettingsFieldKind.Select,
            null, false, null, null, choices);
        Assert.False(CompanionSettingRules.ValidField(select));
        Assert.False(CompanionManagementRules.Matches(request, reply with { Editor = new(select, true, "0") }));
    }

    [Fact]
    public async Task Application_BrowserDeliveryBindsFragmentedRangesToTheSelectedPresentation()
    {
        var worker = new Worker();
        var key = new RuntimeBrowserPresentationKey(worker.Snapshot.RuntimeInstanceId, 1, "studio.last", "1.0.0", new string('c', 64));
        var page = new RuntimeBrowserPageRequest(key, null, 0);
        var file = new RuntimeBrowserFile("index.html", RuntimeBrowserChunk.MaxBytes + 7, new string('a', 64));
        var range = new RuntimeBrowserChunkRequest(key, new string('b', 64), file.Sha256, 0);
        var bytes = Enumerable.Range(0, file.Size).Select(i => (byte)(i % 251)).ToArray();
        var reads = 0;
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(browser: true));
        worker.Handle = async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            if (request.RequestUri!.PathAndQuery == "/api/v1/packages/companion/browser/page")
            {
                Assert.Equal(page, await request.Content!.ReadFromJsonAsync<RuntimeBrowserPageRequest>(token));
                return Json(new RuntimeBrowserPage(key, range.ProjectionIdentity, 0, 1, 1,
                    [new("studio.last.main", "Main")], [file]));
            }
            Assert.Equal("/api/v1/packages/companion/browser/chunk", request.RequestUri.PathAndQuery);
            var query = await request.Content!.ReadFromJsonAsync<RuntimeBrowserChunkRequest>(token);
            Assert.NotNull(query);
            Assert.Equal(range, query with { Offset = 0 });
            var length = Math.Min(RuntimeBrowserChunk.MaxBytes, file.Size - query.Offset);
            var result = new RuntimeBrowserChunk(query, file.Size, bytes.AsMemory(query.Offset, length));
            switch (++reads)
            {
                case 3: return Json(result with { Request = query with { FileSha256 = new string('d', 64) } });
                case 4: return Json(result with { Data = result.Data[..^1] });
                case 5: worker.ChangeEpoch(); break;
            }
            return Json(result);
        };

        await WithApplicationAsync(worker, async (client, _) =>
        {
            var stale = page with { Key = key with { RuntimeInstanceId = Guid.NewGuid() } };
            Assert.Equal(CompanionMessage.Stale, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadBrowserPageAsync(stale, Token))).Code);
            var initial = await client.ReadBrowserPageAsync(page, Token);
            Assert.Equal(file, Assert.Single(initial.Files));
            Assert.Equal(range.ProjectionIdentity, initial.ProjectionIdentity);
            var first = await client.ReadBrowserChunkAsync(range, Token);
            Assert.Equal(RuntimeBrowserChunk.MaxBytes, first.Data.Length);
            Assert.Equal(bytes[..first.Data.Length], first.Data.ToArray());
            var resume = range with { Offset = first.Data.Length };
            Assert.Equal(bytes[resume.Offset..], (await client.ReadBrowserChunkAsync(resume, Token)).Data.ToArray());
            foreach (var error in new[] { CompanionMessage.Unavailable, CompanionMessage.Unavailable, CompanionMessage.Stale })
                Assert.Equal(error, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                    client.ReadBrowserChunkAsync(resume, Token))).Code);
        });
        Assert.Equal(5, reads);
    }

    [Fact]
    public async Task Application_FileBatchesRequireWorkerSupportAndFitTheBoundedReply()
    {
        var worker = new Worker();
        var key = new RuntimeBrowserPresentationKey(worker.Snapshot.RuntimeInstanceId, long.MaxValue,
            new('+', RuntimeCompanionPackagePage.MaxIdLength), new('+', RuntimeCompanionPackagePage.MaxVersionLength), new('a', 64));
        var page = new RuntimeBrowserPageRequest(key, new('b', 64), 1) { BatchFiles = true };
        Assert.False(CompanionBrowserRules.Valid(page with { Page = 0 }));
        Assert.False(CompanionBrowserRules.Valid(page with { ProjectionIdentity = null }));
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(browser: true));
        await WithApplicationAsync(worker, async (client, _) =>
            Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadBrowserPageAsync(page, Token))).Code));

        var files = Enumerable.Range(0, RuntimeBrowserPage.FileBatchSize)
            .Select(i => new RuntimeBrowserFile(new string('f', 197) + $"{i:D3}", 500000, new('c', 64))).ToArray();
        var reply = new RuntimeBrowserPage(key, page.ProjectionIdentity!, 1, 8, 512, [], files);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(reply, CompanionJson.Strict.RuntimeBrowserPage).Length <= CompanionMessage.MaxBytes);
        Assert.False(CompanionBrowserRules.Matches(page with { BatchFiles = false }, reply));
        Assert.False(CompanionBrowserRules.Matches(page, reply with { TotalViews = 9 }));
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(browser: true, batches: true));
        worker.Handle = async (request, token) =>
        {
            Assert.Equal("/api/v1/packages/companion/browser/page", request.RequestUri!.PathAndQuery);
            Assert.Equal(page, await request.Content!.ReadFromJsonAsync<RuntimeBrowserPageRequest>(token));
            return Json(reply);
        };
        await WithApplicationAsync(worker, async (client, _) =>
            Assert.Equal(files, (await client.ReadBrowserPageAsync(page, Token)).Files));
    }

    [Fact]
    public async Task Application_CompressedRangesRequireOptInAndWorkerSupportAndFitTheEnvelope()
    {
        var worker = new Worker();
        var key = new RuntimeBrowserPresentationKey(worker.Snapshot.RuntimeInstanceId, long.MaxValue,
            new('+', RuntimeCompanionPackagePage.MaxIdLength), new('+', RuntimeCompanionPackagePage.MaxVersionLength), new('a', 64));
        var range = new RuntimeBrowserChunkRequest(key, new('b', 64), new('c', 64),
            CompanionBrowserRules.MaxFileBytes - RuntimeBrowserChunk.CompressedBlockBytes) { AcceptZlib = true };
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(browser: true));
        await WithApplicationAsync(worker, async (client, _) =>
            Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadBrowserChunkAsync(range, Token))).Code));

        var data = new byte[RuntimeBrowserChunk.MaxBytes];
        data[0] = 0x78;
        data[1] = 0x5e;
        var reply = new RuntimeBrowserChunk(range, CompanionBrowserRules.MaxFileBytes, data) { Zlib = true };
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(reply, CompanionJson.Strict.RuntimeBrowserChunk).Length <= CompanionMessage.MaxBytes);
        var plain = range with { AcceptZlib = false };
        Assert.False(CompanionBrowserRules.Matches(plain, reply with { Request = plain }));
        Assert.False(CompanionBrowserRules.Matches(range, reply with { Request = plain }));
        Assert.False(CompanionBrowserRules.Matches(range, reply with { FileSize = range.Offset + reply.Data.Length }));
        Assert.False(CompanionBrowserRules.Matches(range, reply with { Data = default }));
        Assert.False(CompanionBrowserRules.Matches(range, reply with { Data = data.Append((byte)0).ToArray() }));
        Assert.False(CompanionBrowserRules.Matches(range, reply with { Data = data.AsMemory(0, 7) }));
        Assert.False(CompanionBrowserRules.Matches(range, reply with { Data = new byte[16] }));
        Assert.False(CompanionBrowserRules.Matches(range, reply with { Data = new byte[] { 0x78, 0x20, 0, 0, 0, 0, 0, 0 } }));
        Assert.DoesNotContain("lib", JsonSerializer.Serialize(reply with { Request = plain, Zlib = false },
            CompanionJson.Strict.RuntimeBrowserChunk));
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(browser: true, zlib: true));
        worker.Handle = async (request, token) =>
        {
            Assert.Equal("/api/v1/packages/companion/browser/chunk", request.RequestUri!.PathAndQuery);
            Assert.Equal(range, await request.Content!.ReadFromJsonAsync<RuntimeBrowserChunkRequest>(token));
            return Json(reply);
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            var received = await client.ReadBrowserChunkAsync(range, Token);
            Assert.Equal(range, received.Request);
            Assert.True(received.Zlib);
            Assert.Equal(reply.Data.Length, received.Data.Length);
        });
    }

    [Fact]
    public async Task Application_PreparingAssetsAndIdleObserversLeaveRoomForNavigationAndActiveReplies()
    {
        var worker = new Worker();
        await WithApplicationAsync(worker, async (client, _) =>
            Assert.False(await client.SupportsPreloadingAsync(Token)));
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(services: true, browser: true));
        var key = new RuntimeBrowserPresentationKey(worker.Snapshot.RuntimeInstanceId, 4, "studio", "1.0.0", new('a', 64));
        var range = new RuntimeBrowserChunkRequest(key, new('b', 64), new('c', 64), 0);
        var active = Guid.NewGuid();
        var ready = Signal();
        var release = Signal();
        var pending = 0;
        async Task WaitAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref pending) == CompanionMessage.MaxChunks + CompanionBrowserRules.MaxSurfaces - 1)
                ready.TrySetResult();
            await release.Task.WaitAsync(token);
        }
        worker.Handle = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/shell/navigation") return Json(worker.Snapshot);
            if (request.RequestUri.AbsolutePath == "/api/v1/packages/companion/browser/chunk")
            {
                Assert.Equal(range, await request.Content!.ReadFromJsonAsync<RuntimeBrowserChunkRequest>(token));
                await WaitAsync(token);
                return Json(new RuntimeBrowserChunk(range, 1, new byte[] { 1 }));
            }
            var envelope = await request.Content!.ReadFromJsonAsync<RuntimeBrowserServiceRequest>(token);
            var frame = envelope!.Frame;
            if (frame.Kind is "preload" or "retire") return Json(new RuntimeBrowserServiceFrame(frame.SurfaceId, "ack", 0, default));
            Assert.Equal("observe", frame.Kind);
            if (frame.SurfaceId == active) return Json(frame with { Kind = "value", Call = 1, Data = new byte[] { 2 } });
            await WaitAsync(token);
            return Json(frame with { Kind = "idle" });
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            Assert.True(await client.SupportsPreloadingAsync(Token));
            var idle = Enumerable.Range(1, CompanionBrowserRules.MaxSurfaces - 1)
                .Select(_ => client.ExchangeAsync(new(Guid.NewGuid(), "observe", 0, default), Token)).ToArray();
            var chunks = Enumerable.Range(0, CompanionMessage.MaxChunks)
                .Select(_ => client.ReadBrowserChunkAsync(range, Token)).ToArray();
            await ready.Task.WaitAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadBrowserChunkAsync(range, Token));
            Assert.Equal(worker.Snapshot, await client.ReadNavigationAsync(Token));
            var reply = await client.ExchangeAsync(new(active, "observe", 0, default), Token);
            Assert.Equal(active, reply.SurfaceId);
            Assert.Equal("value", reply.Kind);
            Assert.All(idle, observation => Assert.False(observation.IsCompleted));
            release.SetResult();
            Assert.All(await Task.WhenAll(idle), frame => Assert.Equal("idle", frame.Kind));
            Assert.All(await Task.WhenAll(chunks), part => Assert.Equal(range, part.Request));
        });
    }

    [Fact]
    public async Task Application_IndependentViewsUseIdleInventoryCapacityWithoutQueuingBehindAnAcquisition()
    {
        var worker = new Worker();
        var key = new RuntimeBrowserPresentationKey(worker.Snapshot.RuntimeInstanceId, 1, "studio", "1.0.0", new('a', 64));
        var page = new RuntimeBrowserPageRequest(key, null, 0);
        var held = Guid.NewGuid();
        var started = Signal();
        var release = Signal();
        var acquiring = Signal();
        var acquired = Signal();
        var checking = Signal();
        var checkedAccess = Signal();
        var reads = 0;
        var submits = 0;
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(services: true, browser: true));
        worker.Handle = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/shell/navigation") return Json(worker.Snapshot);
            if (request.RequestUri.AbsolutePath == "/api/v1/packages/companion/browser/page")
            {
                var read = Interlocked.Increment(ref reads);
                if (read == 2)
                {
                    acquiring.SetResult();
                    await acquired.Task.WaitAsync(token);
                }
                if (read == 3)
                {
                    checking.SetResult();
                    await checkedAccess.Task.WaitAsync(token);
                }
                return Json(new RuntimeBrowserPage(key, new('b', 64), 0, 1, 1,
                    [new("studio.main", "Main")], [new("index.html", 1, new('c', 64))]));
            }
            var envelope = await request.Content!.ReadFromJsonAsync<RuntimeBrowserServiceRequest>(token);
            var frame = envelope!.Frame;
            if (frame.Kind == "submit")
            {
                Interlocked.Increment(ref submits);
                if (frame.SurfaceId == held)
                {
                    started.SetResult();
                    await release.Task.WaitAsync(token);
                }
            }
            return Json(new RuntimeBrowserServiceFrame(frame.SurfaceId, "ack", frame.Call, default));
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            var host = new CompanionHost(_hostId, _host.Fingerprint, new('a', 32));
            var session = new CompanionConnections.Session(new("Test", new(host, Guid.NewGuid()), _phone.Fingerprint), client);
            Task<RuntimeBrowserServiceFrame> SubmitAsync(Guid id) =>
                session.ExchangeAsync(new(id, "submit", 1, new byte[] { 1 }), Token);
            Assert.False(session.CanPrepare);
            await session.ReadBrowserPageAsync(page, Token);
            Assert.True(session.CanPrepare);
            var first = SubmitAsync(held);
            try
            {
                await started.Task.WaitAsync(Token);
                Assert.Equal(worker.Snapshot, await session.ReadAsync(Token).WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal("ack", (await SubmitAsync(Guid.NewGuid())).Kind);
                Assert.False(first.IsCompleted);
            }
            finally { release.TrySetResult(); }
            await first;
            var inventory = session.ReadBrowserPageAsync(page, Token);
            try
            {
                await acquiring.Task.WaitAsync(Token);
                Assert.Equal("ack", (await SubmitAsync(Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(5))).Kind);
                Assert.False(inventory.IsCompleted);
            }
            finally { acquired.TrySetResult(); }
            var check = page with { ProjectionIdentity = (await inventory).ProjectionIdentity };
            var firstCheck = session.ReadBrowserPageAsync(check, Token);
            try
            {
                await checking.Task.WaitAsync(Token);
                var second = await session.ReadBrowserPageAsync(check, Token).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(check.ProjectionIdentity, second.ProjectionIdentity);
                Assert.False(firstCheck.IsCompleted);
            }
            finally { checkedAccess.TrySetResult(); }
            await firstCheck;
            Assert.Equal(4, reads);
            Assert.Equal(3, submits);
        });
    }

    [Fact]
    public async Task Application_ServiceOwnershipIsPrivateToOneConnectionAndRetiredOnRevocation()
    {
        var worker = new Worker();
        var key = new RuntimeBrowserPresentationKey(worker.Snapshot.RuntimeInstanceId, 4, "studio", "1.0.0", new('a', 64));
        var surface = Guid.NewGuid();
        var open = new RuntimeBrowserServiceFrame(surface, "open", 0, default, new(key, new('b', 64), 0), "studio.main");
        var data = Enumerable.Range(0, RuntimeBrowserServiceFrame.MaxFragmentBytes).Select(i => (byte)(i % 251)).ToArray();
        var connections = new List<Guid>();
        var retired = new List<Guid>();
        var desktop = false;
        var launch = false;
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(services: true));
        worker.Handle = async (request, token) =>
        {
            Assert.Equal("/api/v1/packages/companion/browser/service", request.RequestUri!.PathAndQuery);
            Assert.Equal(desktop, request.Headers.TryGetValues(CompanionPackageRules.DesktopHeader, out var scope));
            if (desktop) Assert.Equal("1", Assert.Single(scope!));
            var envelope = await request.Content!.ReadFromJsonAsync<RuntimeBrowserServiceRequest>(token);
            Assert.NotNull(envelope);
            var (owner, frame) = envelope;
            Assert.NotEqual(Guid.Empty, owner);
            Assert.NotEqual(surface, owner);
            if (frame.Kind == "retire")
            {
                Assert.Equal(Guid.Empty, frame.SurfaceId);
                retired.Add(owner);
            }
            else
            {
                Assert.Equal(surface, frame.SurfaceId);
                if (frame.Kind == "open")
                {
                    Assert.Equal(open.Presentation, frame.Presentation);
                    connections.Add(owner);
                }
                Assert.Equal(connections[^1], owner);
                if (frame.Kind is "submit" or "supply") Assert.Equal(data, frame.Data.ToArray());
                if (frame.Kind == "take")
                    return Json(new RuntimeBrowserServiceFrame(surface, launch ? "launch" : "value", 1, data));
            }
            return Json(new RuntimeBrowserServiceFrame(frame.SurfaceId, "ack", frame.Call, default));
        };
        foreach (var local in new[] { false, true })
        {
            desktop = local;
            launch = false;
            await WithApplicationAsync(worker, async (client, revoke) =>
            {
                Assert.Equal("ack", (await client.ExchangeAsync(open, Token)).Kind);
                await client.ExchangeAsync(new(surface, "submit", 1, data), Token);
                await client.ExchangeAsync(new(surface, "supply", 1, data), Token);
                var result = await client.ExchangeAsync(new(surface, "take", 0, default), Token);
                Assert.Equal(data, result.Data.ToArray());
                launch = true;
                Task<RuntimeBrowserServiceFrame> TakeLaunch() => client.ExchangeAsync(new(surface, "take", 0, default), Token);
                if (desktop) Assert.Equal("launch", (await TakeLaunch()).Kind);
                else Assert.Equal(CompanionMessage.Unavailable, (await Assert.ThrowsAsync<CompanionRequestException>(TakeLaunch)).Code);
                await revoke();
            }, desktop: desktop);
        }
        Assert.Equal(2, connections.Distinct().Count());
        Assert.Equal(connections, retired);

        var dispatched = 0;
        worker.Handle = async (request, token) =>
        {
            var envelope = await request.Content!.ReadFromJsonAsync<RuntimeBrowserServiceRequest>(token);
            Assert.NotNull(envelope);
            var frame = envelope.Frame;
            var ack = new RuntimeBrowserServiceFrame(frame.SurfaceId, "ack", frame.Call, default);
            switch (++dispatched)
            {
                case 1: return Json(ack with { Call = 1 });
                case 2: return Json(ack with { SurfaceId = Guid.NewGuid() });
                case 3: worker.ChangeEpoch(); break;
            }
            return Json(ack);
        };
        await WithApplicationAsync(worker, async (client, _) =>
        {
            var stale = open with { Presentation = open.Presentation! with { Key = key with { RuntimeInstanceId = Guid.NewGuid() } } };
            Assert.Equal(CompanionMessage.Stale, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ExchangeAsync(stale, Token))).Code);
            Assert.Equal(0, dispatched);
            foreach (var expected in new[] { CompanionMessage.Unavailable, CompanionMessage.Unavailable, CompanionMessage.Stale })
                Assert.Equal(expected, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                    client.ExchangeAsync(open with { SurfaceId = Guid.NewGuid() }, Token))).Code);
        });
        // Teardown must never retire a service on a replacement worker.
        Assert.Equal(3, dispatched);
    }

    [Fact]
    public async Task Application_RequiresNegotiationAndSuppressesLocalProblemDetails()
    {
        var worker = new Worker();
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(supported: false));
        await WithApplicationAsync(worker, async (client, _) =>
        {
            var error = await Assert.ThrowsAsync<CompanionRequestException>(() => client.UpdateNavigationAsync(worker.Update, Token));
            Assert.Equal(CompanionMessage.Unsupported, error.Code);
        });
        worker.Negotiate = _ => Task.FromResult(worker.Handshake(packages: false));
        worker.Handle = (request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? Json(worker.Snapshot)
            : new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = JsonContent.Create(new { title = "private diagnostic", code = "runtime.v1.conflict",
                    detail = "private-credential", details = new { path = "/private/home" } }),
            });
        await WithApplicationAsync(worker, async (client, _) =>
        {
            var unsupported = await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadPackagesAsync(worker.Snapshot.RuntimeInstanceId, 0, Token));
            Assert.Equal(CompanionMessage.Unsupported, unsupported.Code);
            var page = new RuntimeBrowserPageRequest(new(worker.Snapshot.RuntimeInstanceId, 1,
                "studio.last", "1.0.0", new string('c', 64)), null, 0);
            Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ReadBrowserPageAsync(page, Token))).Code);
            Assert.Equal(CompanionMessage.Unsupported, (await Assert.ThrowsAsync<CompanionRequestException>(() =>
                client.ExchangeAsync(new(Guid.NewGuid(), "take", 0, default), Token))).Code);
            var error = await Assert.ThrowsAsync<CompanionRequestException>(() => client.UpdateNavigationAsync(worker.Update, Token));
            Assert.Equal(CompanionMessage.Conflict, error.Code);
            foreach (var secret in new[] { "private diagnostic", "private-credential", "/private/home" })
                Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
            Assert.Equal(worker.Snapshot, await client.ReadNavigationAsync(Token));
        });
        Assert.Equal(2, worker.Handshakes);
    }

    [Fact]
    public async Task Application_MalformedCommandsAndReusedCallNumbersCannotReachTheWorker()
    {
        var worker = new Worker();
        await using var owner = Open();
        var profile = await EnrollAsync(owner, _phone, "Phone");
        using var wire = await CompanionTestLink.OpenAsync(Token);
        await using var connection = await ResumeAsync(owner, _phone, profile, wire);
        var client = connection.Client;
        var server = ServeAsync(connection.Session, worker);
        var body = JsonSerializer.Serialize(worker.Update, CompanionJson.Strict.RuntimeShellNavigationUpdate);
        uint id = 0;
        var key = new RuntimeBrowserPresentationKey(worker.Snapshot.RuntimeInstanceId, 1, "studio.last", "1.0.0", new string('c', 64));
        var malformed = JsonSerializer.Serialize(new RuntimeBrowserPageRequest(key, null, 1), CompanionJson.Strict.RuntimeBrowserPageRequest);
        var take = JsonSerializer.Serialize(new RuntimeBrowserServiceFrame(Guid.NewGuid(), "take", 0, default),
            CompanionJson.Strict.RuntimeBrowserServiceFrame);
        foreach (var (code, json) in new[]
        {
            (CompanionMessage.UpdateNavigation, "null"),
            (CompanionMessage.UpdateNavigation, "{}"),
            (CompanionMessage.UpdateNavigation, "{\"expectedRevision\":0," + body[1..]),
            (CompanionMessage.UpdateNavigation, "{\"url\":\"/api/host/v1/shutdown\"," + body[1..]),
            (CompanionMessage.ReadBrowserPage, malformed),
            (CompanionMessage.ReadBrowserPage, "{\"page\":0," + malformed[1..]),
            (CompanionMessage.ReadBrowserChunk, JsonSerializer.Serialize(new RuntimeBrowserChunkRequest(
                key, new string('b', 64), "../index.html", 0), CompanionJson.Strict.RuntimeBrowserChunkRequest)),
            (CompanionMessage.BrowserService, "{\"connectionId\":\"" + Guid.NewGuid() + "\"," + take[1..]),
            (CompanionMessage.BrowserService, take.Replace("\"take\"", "\"retire\"")),
            (CompanionMessage.BrowserService, take.Replace("\"take\"", "\"submit\"")),
        })
        {
            var request = new CompanionMessage(code, ++id, System.Text.Encoding.UTF8.GetBytes(json));
            await request.WriteAsync(client.WriteAsync, Token);
            var response = await CompanionMessage.ReadAsync(await client.ReadAsync(Token), false, t => client.ReadAsync(t), Token);
            Assert.Equal(CompanionMessage.Invalid, response.Code);
            Assert.Equal(id, response.Id);
            Assert.Empty(response.Body);
        }
        await new CompanionMessage(CompanionMessage.ReadNavigation, id, []).WriteAsync(client.WriteAsync, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => server.WaitAsync(Token));
        Assert.Equal(0, worker.Handshakes);
        Assert.True(connection.Session.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public async Task Application_MalformedResponseRetainsRejectionWhenPendingCallsAreCancelled()
    {
        await using var owner = Open();
        var profile = await EnrollAsync(owner, _phone, "Phone");
        using var wire = await CompanionTestLink.OpenAsync(Token);
        await using var connection = await ResumeAsync(owner, _phone, profile, wire);
        await using var client = new CompanionApplicationClient(connection.Client);
        var waiting = client.ReadNavigationAsync(Token);
        await connection.Session.ReadAsync(Token);
        await connection.Session.WriteAsync(new byte[] { 0 }, Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(client.Lifetime.IsCancellationRequested && client.Rejected);
    }

    [Fact]
    public async Task Application_FramingRejectsUnboundedOrAmbiguousMessagesBeforeReadingMore()
    {
        foreach (var header in new byte[][]
        {
            [CompanionMessage.UpdateNavigation, 0,0,0,1, 0,0,128,1], // > 32 KiB
            [CompanionMessage.UpdateNavigation, 0,0,0,1, 0,0,0,2, 0], // incomplete first frame
            [CompanionMessage.ReadNavigation, 0,0,0,0, 0,0,0,0],
            [CompanionMessage.ReadPackages, 0,0,0,1, 0,0,0,0],
            [CompanionMessage.WaitPackages, 0,0,0,1, 0,0,0,4, 0,0,0,1],
            [CompanionMessage.Cancel, 0,0,0,1, 0,0,0,1, 0],
            "POST /api/host/v1/shutdown"u8.ToArray(),
        })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                CompanionMessage.ReadAsync(header, true, _ => throw new InvalidOperationException(), Token));
    }

    private async Task WithApplicationAsync(Worker worker, Func<CompanionApplicationClient, Func<Task>, Task> test,
        bool manage = false, bool stacks = false, string? fields = null, bool desktop = false)
    {
        await using var owner = Open();
        var key = Key();
        var profile = await EnrollAsync(owner, key, "Phone", manage);
        if (stacks) Assert.True(await owner.SetStackManagementAsync(profile.DeviceId, true));
        if (fields is not null) Assert.True(await owner.SetWorkerSettingsAsync(profile.DeviceId, fields));
        using var wire = await CompanionTestLink.OpenAsync(Token);
        await using var connection = await ResumeAsync(owner, key, profile, wire);
        var server = ServeAsync(connection.Session, worker, desktop);
        try
        {
            await using var client = new CompanionApplicationClient(connection.Client);
            await test(client, async () => Assert.True(await owner.RevokeAsync(profile.DeviceId)));
        }
        finally
        {
            try { await server.WaitAsync(Token); }
            catch (Exception error) when (!Token.IsCancellationRequested && connection.Session.Lifetime.IsCancellationRequested
                && error is WebSocketException or EndOfStreamException or OperationCanceledException
                    or ObjectDisposedException or UnauthorizedAccessException) { }
        }
    }

    private static async Task ServeAsync(CompanionSession session, Worker worker, bool desktop = false)
        => await new CompanionApplicationServer(session, worker, _ => new Handler(worker), desktop)
            .RunAsync(await session.ReadAsync(session.Lifetime));

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class Worker : IRuntimeWorkerConnectionSource
    {
        private RuntimeWorkerConnection _connection = new(
            new(RuntimeIpcEndpoint.LogicalRuntimeUrl, "private-credential"),
            new(RuntimeIpcTransportKind.NamedPipe, "test-worker"), 1);
        internal RuntimeShellNavigationSnapshot Snapshot { get; } = new(Guid.NewGuid(), 7, 0, null, new());
        internal RuntimeCompanionPackagePage Packages => new(Snapshot.RuntimeInstanceId, 1, 7, RuntimeBootstrapState.Ready,
            false, 1, RuntimeCompanionPackagePage.PageSize + 1,
            [new("studio.last", "Last", "1.0.0", new string('c', 64), PackageReadinessState.Ready, true)]);
        internal RuntimeShellNavigationUpdate Update => new(Snapshot.RuntimeInstanceId, 0, Guid.NewGuid(), new());
        internal int Handshakes;
        internal Func<CancellationToken, Task<HttpResponseMessage>>? Negotiate;
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Handle = (_, _) =>
            throw new InvalidOperationException("Unexpected dispatch.");
        internal HttpResponseMessage Handshake(bool supported = true, bool packages = true, bool browser = false,
            bool services = false, bool menu = false, bool management = false, bool stacks = false, bool groups = false,
            bool fields = false, bool batches = false, bool zlib = false)
            => Json(new RuntimeHandshakeResponse(RuntimeProtocol.Identity, 1, 1, 1, Snapshot.RuntimeInstanceId,
                [RuntimeProtocolFeatures.VersionedApiV1, RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1,
                    browser ? RuntimeProtocolFeatures.CompanionBrowserV1 : "no-browser",
                    batches ? RuntimeProtocolFeatures.CompanionBrowserFileBatchesV1 : "no-batches",
                    zlib ? RuntimeProtocolFeatures.CompanionBrowserZlibV1 : "no-zlib",
                    menu ? RuntimeProtocolFeatures.CompanionMenuV1 : "no-menu",
                    groups ? RuntimeProtocolFeatures.CompanionSettingsGroupsV1 : "no-groups",
                    management ? RuntimeProtocolFeatures.CompanionManagementV1 : "no-management",
                    stacks ? RuntimeProtocolFeatures.CompanionStacksV1 : "no-stacks",
                    fields ? RuntimeProtocolFeatures.CompanionWorkerSettingsV1 : "no-fields",
                    services ? RuntimeProtocolFeatures.CompanionServicesV1 : "no-services",
                    packages ? RuntimeProtocolFeatures.CompanionPackagesV1 : "previous",
                    supported ? RuntimeProtocolFeatures.ShellNavigationV1 : "older"], new("Worker", "1", "1")));
        public RuntimeWorkerConnection GetWorkerConnection() => Volatile.Read(ref _connection);
        internal void ChangeEpoch() => Volatile.Write(ref _connection, _connection with { WorkerEpoch = 2 });
    }

    private sealed class Handler(Worker worker) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("Bearer private-credential", request.Headers.Authorization?.ToString());
            Assert.Equal(RuntimeIpcEndpoint.LogicalRuntimeUrl.Host, request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath != "/api/handshake") return worker.Handle(request, token);
            Interlocked.Increment(ref worker.Handshakes);
            return worker.Negotiate?.Invoke(token) ?? Task.FromResult(worker.Handshake());
        }
    }
}
