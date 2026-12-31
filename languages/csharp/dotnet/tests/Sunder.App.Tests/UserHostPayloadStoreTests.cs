using Sunder.App.Services;
using Sunder.Host.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed class UserHostPayloadStoreTests
{
    [MacOsFact]
    public void MacOsSupervisorKeepsItsLaunchPathThroughUpgradesAndRollback()
    {
        var root = CreateRoot();
        try
        {
            var payloadRoot = Path.Combine(root, "payloads");
            string? executable = null;
            string? previousSource = null;
            for (var version = 1; version <= 3; version++)
            {
                var source = Path.Combine(root, $"source-{version}");
                var bundled = MacOsSupervisorBundle.ExecutablePath(source);
                Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
                File.WriteAllText(bundled, $"supervisor-{version}");
                var resources = Directory.CreateDirectory(Path.Combine(source, "Sunder Supervisor.app", "Contents", "Resources"));
                File.WriteAllText(Path.Combine(resources.FullName, "Sunder.Host.Supervisor.dll"), $"managed-{version}");
                var store = new UserHostPayloadStore(source, payloadRoot, $"{version}.0.0");
                using var payload = store.Prepare();
                if (previousSource is not null) Assert.Equal(previousSource, payload.Previous?.DirectoryPath);
                var launchPath = store.PrepareExecutableForLaunch(payload);
                executable ??= launchPath;
                Assert.Equal(executable, launchPath);
                Assert.NotEqual(payload.ExecutablePath, launchPath);
                var launcherDirectory = Path.GetDirectoryName(launchPath)!;
                var managedDirectory = Path.Combine(Directory.GetParent(launcherDirectory)!.FullName, "Resources");
                Assert.Equal(MacOsSupervisorBundle.PayloadDirectory(launcherDirectory),
                    MacOsSupervisorBundle.PayloadDirectory(managedDirectory + Path.DirectorySeparatorChar));
                Assert.Equal($"supervisor-{version}", File.ReadAllText(launchPath));
                Assert.Equal($"managed-{version}", File.ReadAllText(Path.Combine(managedDirectory, "Sunder.Host.Supervisor.dll")));
                var finderMetadata = Path.Combine(MacOsSupervisorBundle.PayloadDirectory(launcherDirectory), ".DS_Store");
                File.WriteAllText(finderMetadata, "Finder");
                Assert.Equal(launchPath, store.PrepareExecutableForLaunch(payload));
                Assert.True(File.Exists(finderMetadata)); // No unnecessary swap after revealing the bundle.
                if (payload.Previous is { } previous)
                {
                    Assert.Equal(executable, store.PrepareExecutableForLaunch(previous));
                    Assert.Equal($"supervisor-{version - 1}", File.ReadAllText(executable));
                    Assert.Equal($"managed-{version - 1}", File.ReadAllText(Path.Combine(managedDirectory, "Sunder.Host.Supervisor.dll")));
                    Assert.Equal(executable, store.PrepareExecutableForLaunch(payload));
                }
                Assert.Null(store.GetVerifiedMacOsSupervisor());
                store.Commit(payload);
                var activeBundle = Directory.GetParent(launcherDirectory)!.Parent!.FullName;
                Assert.Equal(activeBundle, store.GetVerifiedMacOsSupervisor());
                const string display = "Sunder.Host.ProcessDisplay.dll";
                Assert.Equal(activeBundle, MacOsSupervisorBundle.RuntimeBundlePath(
                    Path.Combine(managedDirectory, "RuntimeHost", display)));
                var runtime = Path.Combine(managedDirectory, "RuntimeHost", "Sunder Runtime.app");
                Assert.Equal(runtime, MacOsSupervisorBundle.RuntimeBundlePath(
                    Path.Combine(runtime, "Contents", "Resources", display)));
                Assert.Null(MacOsSupervisorBundle.RuntimeBundlePath(
                    Path.Combine(source, "Sunder Runtime.app", "Contents", "Resources", display)));
                Assert.Null(MacOsSupervisorBundle.RuntimeBundlePath(Path.Combine(source, "RuntimeHost", display)));
                Assert.Equal($"supervisor-{version}", File.ReadAllText(executable));
                File.WriteAllText(launchPath, "changed after commit");
                Assert.Null(store.GetVerifiedMacOsSupervisor());
                previousSource = payload.DirectoryPath;
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Prepare_StagesCompletePayloadOutsideAppDirectory()
    {
        var root = CreateRoot();
        try
        {
            var source = CreatePayloadSource(root, "source-v1", "one");
            var payloadRoot = Path.Combine(root, "user-host", "payloads");
            var store = new UserHostPayloadStore(source, payloadRoot, "1.2.3");

            using var payload = store.Prepare();

            Assert.StartsWith(Path.GetFullPath(payloadRoot), payload.ExecutablePath, PathComparison);
            Assert.True(File.Exists(payload.ExecutablePath));
            Assert.Equal("nested-one", File.ReadAllText(Path.Combine(payload.DirectoryPath, "RuntimeHost", "worker.dat")));
            Assert.Null(payload.Previous);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [WindowsFact]
    public void Prepare_ParallelOpensKeepTheOrderedIdentityAndReleasePartialGroups()
    {
        var root = CreateRoot();
        try
        {
            var source = CreatePayloadSource(root, "source", "one");
            for (var n = 34; n >= 0; --n)
                File.WriteAllBytes(Path.Combine(source, $"part-{n:00}.dat"), Enumerable.Repeat((byte)n, n).ToArray());
            var store = new UserHostPayloadStore(source, Path.Combine(root, "payloads"), "1.0.0");
            using (File.Open(Path.Combine(source, "part-33.dat"), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<IOException>(() => store.Prepare());
            foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();

            using var payload = store.Prepare();
            // Same path, mode, length and byte sequence as the serial verifier.
            Assert.Equal("212DE9F7612C45B39F08888ED358C0FA176A32B9D373113805BDC35E20A0A640", payload.ContentSha256);
            File.WriteAllBytes(Path.Combine(payload.DirectoryPath, "part-34.dat"), new byte[34]);
            Assert.Throws<InvalidDataException>(() => store.Commit(payload));
            Assert.Null(store.CommittedDeploymentIdentity);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Commit_AdvancesDescriptorAndRemovesPreviousPayload()
    {
        var root = CreateRoot();
        try
        {
            var payloadRoot = Path.Combine(root, "user-host", "payloads");
            var firstStore = new UserHostPayloadStore(
                CreatePayloadSource(root, "source-v1", "one"),
                payloadRoot,
                "1.0.0");
            var first = firstStore.Prepare();
            firstStore.Commit(first);

            var secondStore = new UserHostPayloadStore(
                CreatePayloadSource(root, "source-v2", "two"),
                payloadRoot,
                "2.0.0");
            var second = secondStore.Prepare();

            Assert.Equal(first.DirectoryPath, second.Previous?.DirectoryPath);
            Assert.True(Directory.Exists(first.DirectoryPath));

            secondStore.Commit(second);

            Assert.False(Directory.Exists(first.DirectoryPath));
            Assert.True(Directory.Exists(second.DirectoryPath));
            Assert.Contains("2.0.0", File.ReadAllText(Path.Combine(payloadRoot, "current.json")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnixFact]
    public void Prepare_RejectsLinksInBundledPayload()
    {
        var root = CreateRoot();
        try
        {
            var source = CreatePayloadSource(root, "source", "one");
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            Directory.CreateSymbolicLink(Path.Combine(source, "unsafe-link"), outside);
            var store = new UserHostPayloadStore(source, Path.Combine(root, "payloads"), "1.0.0");

            var exception = Assert.Throws<InvalidDataException>(() => store.Prepare());

            Assert.Contains("unsupported link", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Prepare_WhenStagedPayloadIsCorrupted_RestagesBundledContent()
    {
        var root = CreateRoot();
        try
        {
            var source = CreatePayloadSource(root, "source", "original");
            var payloadRoot = Path.Combine(root, "payloads");
            var store = new UserHostPayloadStore(source, payloadRoot, "1.0.0");
            var first = store.Prepare();
            store.Commit(first);
            File.WriteAllText(first.ExecutablePath, "corrupted");

            var repaired = store.Prepare();

            Assert.Equal("original", File.ReadAllText(repaired.ExecutablePath));
            Assert.NotEqual(first.DirectoryPath, repaired.DirectoryPath);
            Assert.True(repaired.ReplacesCurrent);
            Assert.Null(repaired.Previous);

            store.Commit(repaired);

            Assert.False(Directory.Exists(first.DirectoryPath));
            Assert.True(Directory.Exists(repaired.DirectoryPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Prepare_WhenSameVersionContentChanges_StagesNewDeploymentIdentity()
    {
        var root = CreateRoot();
        try
        {
            var source = CreatePayloadSource(root, "source", "one");
            var payloadRoot = Path.Combine(root, "payloads");
            var firstStore = new UserHostPayloadStore(source, payloadRoot, "1.0.0");
            var first = firstStore.Prepare();
            var firstIdentity = first.DeploymentIdentity;
            var firstPath = first.DirectoryPath;
            firstStore.Commit(first);
            File.WriteAllText(Path.Combine(source, "RuntimeHost", "worker.dat"), "nested-two");
            var secondStore = new UserHostPayloadStore(source, payloadRoot, "1.0.0");

            using var second = secondStore.Prepare();

            Assert.NotEqual(firstIdentity, second.DeploymentIdentity);
            Assert.NotEqual(firstPath, second.DirectoryPath);
            Assert.Equal(firstPath, second.Previous?.DirectoryPath);
            Assert.True(second.ReplacesCurrent);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Matches_RejectsSameVersionHostWithoutRequiredLifecycleProtocol()
    {
        var root = CreateRoot();
        try
        {
            var store = new UserHostPayloadStore(
                CreatePayloadSource(root, "source", "one"),
                Path.Combine(root, "payloads"),
                "1.0.0");
            using var payload = store.Prepare();
            var handshake = new HostHandshakeResponse(
                HostProtocol.Identity,
                HostProtocol.CurrentRevision,
                HostProtocol.MinimumSupportedRevision,
                HostProtocol.MaximumSupportedRevision,
                Guid.NewGuid(),
                Guid.NewGuid(),
                [HostProtocolFeatures.RuntimeGatewayV1],
                new HostProductVersionDiagnostics("Sunder.Host.Supervisor", "1.0.0", "1.0.0"))
            {
                DeploymentIdentity = payload.DeploymentIdentity,
            };

            Assert.False(store.Matches(payload, handshake));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Matches_UsesDeploymentIdentityInsteadOfProductVersion()
    {
        var root = CreateRoot();
        try
        {
            var store = new UserHostPayloadStore(
                CreatePayloadSource(root, "source", "one"),
                Path.Combine(root, "payloads"),
                "1.0.0");
            using var payload = store.Prepare();
            var handshake = new HostHandshakeResponse(
                HostProtocol.Identity,
                HostProtocol.CurrentRevision,
                HostProtocol.MinimumSupportedRevision,
                HostProtocol.MaximumSupportedRevision,
                Guid.NewGuid(),
                Guid.NewGuid(),
                [
                    HostProtocolFeatures.RuntimeGatewayV1,
                    HostProtocolFeatures.RuntimeLifecycleV1,
                    HostProtocolFeatures.DurableOperationsV1,
                    HostProtocolFeatures.RuntimeStartupDiagnosticsV1,
                ],
                new HostProductVersionDiagnostics("Sunder.Host.Supervisor", "different", "different"))
            {
                DeploymentIdentity = payload.DeploymentIdentity,
            };

            Assert.True(store.Matches(payload, handshake));
            Assert.False(store.Matches(payload, handshake with
            {
                DeploymentIdentity = HostDeploymentIdentity.FromSha256(new string('a', 64)),
            }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Commit_WhenStagedBytesChange_RejectsDeployment()
    {
        var root = CreateRoot();
        try
        {
            var store = new UserHostPayloadStore(
                CreatePayloadSource(root, "source", "one"),
                Path.Combine(root, "payloads"),
                "1.0.0");
            var payload = store.Prepare();
            File.WriteAllText(payload.ExecutablePath, "changed-after-prepare");

            Assert.Throws<InvalidDataException>(() => store.Commit(payload));

            store.Abandon(payload);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Prepare_RejectsNonEmptyUnidentifiedPayloadRoot()
    {
        var root = CreateRoot();
        try
        {
            var payloadRoot = Path.Combine(root, "not-a-payload-root");
            Directory.CreateDirectory(payloadRoot);
            File.WriteAllText(Path.Combine(payloadRoot, "keep.txt"), "unrelated");
            var store = new UserHostPayloadStore(
                CreatePayloadSource(root, "source", "one"),
                payloadRoot,
                "1.0.0");

            var exception = Assert.Throws<InvalidDataException>(() => store.Prepare());

            Assert.Contains("non-empty", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(payloadRoot, "keep.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RemoveStagedPayloads_DeletesIdentifiedRootWhileExternalLockRemains()
    {
        var root = CreateRoot();
        try
        {
            var payloadRoot = Path.Combine(root, "user-host", "payloads");
            var store = new UserHostPayloadStore(
                CreatePayloadSource(root, "source", "one"),
                payloadRoot,
                "1.0.0");
            store.Commit(store.Prepare());

            Assert.False(store.InstallationLockPath.StartsWith(
                Path.GetFullPath(payloadRoot) + Path.DirectorySeparatorChar,
                PathComparison));
            Assert.True(UserHostPayloadStore.TryRemoveStagedPayloads(payloadRoot, TimeSpan.Zero));

            Assert.False(Directory.Exists(payloadRoot));
            Assert.True(File.Exists(store.InstallationLockPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RemoveStagedPayloads_WhenInstallationLockIsBusy_PreservesPayload()
    {
        var root = CreateRoot();
        try
        {
            var payloadRoot = Path.Combine(root, "user-host", "payloads");
            var store = new UserHostPayloadStore(
                CreatePayloadSource(root, "source", "one"),
                payloadRoot,
                "1.0.0");
            var payload = store.Prepare();
            store.Commit(payload);

            using (var held = new FileStream(
                       store.InstallationLockPath,
                       FileMode.OpenOrCreate,
                       FileAccess.ReadWrite,
                       FileShare.None))
            {
                Assert.False(UserHostPayloadStore.TryRemoveStagedPayloads(payloadRoot, TimeSpan.Zero));
                Assert.True(Directory.Exists(payload.DirectoryPath));
            }

            Assert.True(UserHostPayloadStore.TryRemoveStagedPayloads(payloadRoot, TimeSpan.Zero));
            Assert.False(Directory.Exists(payloadRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DisposedActivationCannotCommitOrRecreateRemovedPayloadRoot()
    {
        var root = CreateRoot();
        try
        {
            var payloadRoot = Path.Combine(root, "user-host", "payloads");
            var store = new UserHostPayloadStore(
                CreatePayloadSource(root, "source", "one"),
                payloadRoot,
                "1.0.0");
            var payload = store.Prepare();
            payload.Dispose();
            Assert.True(UserHostPayloadStore.TryRemoveStagedPayloads(payloadRoot, TimeSpan.Zero));

            Assert.Throws<InvalidOperationException>(() => store.Commit(payload));
            store.Abandon(payload);

            Assert.False(Directory.Exists(payloadRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Prepare_HoldsActivationLockUntilTransactionCompletes()
    {
        var root = CreateRoot();
        try
        {
            var payloadRoot = Path.Combine(root, "user-host", "payloads");
            var firstStore = new UserHostPayloadStore(
                CreatePayloadSource(root, "source-v1", "one"),
                payloadRoot,
                "1.0.0");
            var secondStore = new UserHostPayloadStore(
                CreatePayloadSource(root, "source-v2", "two"),
                payloadRoot,
                "2.0.0");
            using var first = firstStore.Prepare();

            var exception = Assert.Throws<InvalidOperationException>(() => secondStore.Prepare());

            Assert.Contains("updating", exception.Message, StringComparison.OrdinalIgnoreCase);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            Assert.Throws<OperationCanceledException>(() => secondStore.Prepare(TimeSpan.FromSeconds(5), cancellation.Token));
            var waiting = Task.Run(() => secondStore.Prepare(TimeSpan.FromSeconds(5), default));
            firstStore.Commit(first);
            using var second = await waiting;
            secondStore.Commit(second);
            Assert.Contains("2.0.0", File.ReadAllText(Path.Combine(payloadRoot, "current.json")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RemoveStagedPayloads_WhenRootIsUnidentified_PreservesContents()
    {
        var root = CreateRoot();
        try
        {
            var payloadRoot = Path.Combine(root, "not-a-payload-root");
            Directory.CreateDirectory(payloadRoot);
            var sentinel = Path.Combine(payloadRoot, "keep.txt");
            File.WriteAllText(sentinel, "unrelated");

            Assert.Throws<InvalidDataException>(() =>
                UserHostPayloadStore.TryRemoveStagedPayloads(payloadRoot, TimeSpan.Zero));

            Assert.True(File.Exists(sentinel));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-user-host-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string CreatePayloadSource(string root, string name, string content)
    {
        var source = Path.Combine(root, name);
        var worker = Path.Combine(source, "RuntimeHost");
        Directory.CreateDirectory(worker);
        var executable = Path.Combine(
            source,
            OperatingSystem.IsWindows() ? "Sunder.Host.Supervisor.exe" : "Sunder.Host.Supervisor");
        File.WriteAllText(executable, content);
        File.WriteAllText(Path.Combine(worker, "worker.dat"), $"nested-{content}");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                executable,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return source;
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
