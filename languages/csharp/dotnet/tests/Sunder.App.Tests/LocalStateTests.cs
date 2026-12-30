using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Sunder.App.Services;
using Sunder.Package.Projections;
using Sunder.Runtime.Client;
using Xunit;

namespace Sunder.App.Tests;

public sealed class LocalStateTests
{
    [Fact]
    public void AppStateRoot_UsesExplicitOverride()
    {
        var configuredRoot = Path.Combine(Path.GetTempPath(), "sunder-app-state-override");

        Assert.Equal(Path.GetFullPath(configuredRoot), AppLocalState.ResolveRootPath(configuredRoot));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public Task Runtime_owned_identity_and_canonicalization_support_long_windows_paths()
        => Sunder.Core.TestSupport.TemporaryDirectoryScope.RunAsync("sunder-owned-long-path", scope =>
        {
            var directory = scope.GetPath(new string('a', 100), new string('b', 100));
            RuntimeOwnedFileSystem.CreateDirectory(directory);
            Assert.True(directory.Length > 260);
            Assert.Equal(directory, RuntimeOwnedFileSystem.GetCanonicalPhysicalPath(directory));
            var identity = RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(directory);
            Assert.Equal(identity, RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(@"\\?\" + directory));

            var original = Path.Combine(directory, "original.json");
            using (var file = RuntimeOwnedFileSystem.CreateFile(original, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None, 4096, FileOptions.None))
                file.WriteByte(1);
            var fileIdentity = RuntimeOwnedFileSystem.GetMutableRegularFileIdentity(directory, original);
            var retired = Path.Combine(directory, "retired.json");
            File.Move(original, retired);
            RuntimeOwnedFileSystem.ValidateMutableRegularFileIdentity(directory, retired, fileIdentity);
            Assert.Equal(retired, RuntimeOwnedFileSystem.GetCanonicalPhysicalPath(retired));
            Assert.False(File.Exists(original));
            return Task.CompletedTask;
        });

    [Fact]
    public void Fresh_runtime_and_app_roots_initialize_their_current_schemas_atomically()
    {
        var root = CreateTempDirectory();
        var runtimeRoot = Path.Combine(root, "runtime", "v2");
        var appRoot = Path.Combine(root, "app", "v1");

        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        AppLocalState.EnsureInitialized(appRoot);

        AssertSchema(Path.Combine(runtimeRoot, "schema.json"), "sunder.runtime.local-state");
        AssertSchema(Path.Combine(appRoot, "schema.json"), "sunder.app.local-state");
        Assert.Empty(Directory.EnumerateFiles(runtimeRoot, "*.tmp"));
        Assert.Empty(Directory.EnumerateFiles(appRoot, "*.tmp"));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task Runtime_creation_authors_user_ownership_but_never_repairs_existing_security()
    {
        var root = CreateTempDirectory();
        try
        {
            var state = Path.Combine(root, "runtime");
            RuntimeLocalState.EnsureInitialized(state);
            using var identity = WindowsIdentity.GetCurrent();
            var user = Assert.IsType<SecurityIdentifier>(identity.User);
            Assert.Equal(user, new DirectoryInfo(state).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
            var schema = Path.Combine(state, RuntimeLocalState.SchemaFileName);
            Assert.Equal(user, new FileInfo(schema).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
            RuntimeOwnedFileSystem.ValidateMutableDirectory(state, state);
            RuntimeOwnedFileSystem.ValidateMutableRegularFile(state, schema);

            // Reset has its own first-use root, lease and receipt publication
            // paths. Elevated Windows tokens must author the user owner there too.
            var resetRoot = Path.Combine(root, "reset", "v2");
            var receiptDirectory = Path.Combine(resetRoot, RuntimeStateDescriptor.ResetReceiptDirectory);
            var reset = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, resetRoot, afterStarted: () =>
            {
                var startedReceipt = Assert.Single(Directory.EnumerateFiles(receiptDirectory, "*.json"));
                Assert.Equal(user, new FileInfo(startedReceipt).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
                RuntimeOwnedFileSystem.ValidateMutableRegularFile(resetRoot, startedReceipt);
            });
            Assert.True(reset.Success);
            Assert.NotNull(reset.ReceiptRelativePath);
            foreach (var directory in new[] { resetRoot, receiptDirectory })
            {
                Assert.Equal(user, new DirectoryInfo(directory).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
                RuntimeOwnedFileSystem.ValidateMutableDirectory(resetRoot, directory);
            }
            var resetLease = Path.Combine(resetRoot, RuntimeLocalState.LeaseFileName);
            var resetReceipt = Path.Combine(resetRoot, reset.ReceiptRelativePath);
            foreach (var file in new[] { resetLease, resetReceipt, Path.Combine(resetRoot, RuntimeLocalState.SchemaFileName) })
            {
                Assert.Equal(user, new FileInfo(file).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
                RuntimeOwnedFileSystem.ValidateMutableRegularFile(resetRoot, file);
            }
            AssertCompletedReceipt(resetRoot, reset.ReceiptRelativePath);
            var receiptSecurity = new DirectoryInfo(receiptDirectory).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
            var receiptBytes = File.ReadAllBytes(resetReceipt);
            Assert.True((await RuntimeStateReset.ResetStartupCacheAsync(TimeSpan.Zero, resetRoot)).Success);
            Assert.Equal(receiptBytes, File.ReadAllBytes(resetReceipt));
            Assert.Equal(receiptSecurity, new DirectoryInfo(receiptDirectory).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All));

            var existing = Path.Combine(root, "existing");
            Directory.CreateDirectory(existing);
            var before = new DirectoryInfo(existing).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
            RuntimeOwnedFileSystem.CreateDirectory(existing);
            Assert.Equal(before, new DirectoryInfo(existing).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All));
            // Elevated runners normally exercise this foreign default-owner branch.
            if (!user.Equals(new DirectoryInfo(existing).GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            {
                Assert.Throws<InvalidDataException>(() => RuntimeOwnedFileSystem.ValidateMutableDirectory(existing, existing));
                var rejected = await Assert.ThrowsAsync<InvalidDataException>(() => RuntimeStateReset.ResetAsync(TimeSpan.Zero, existing));
                Assert.Contains("not owned by the current Windows user", rejected.Message, StringComparison.Ordinal);
                Assert.Equal(before, new DirectoryInfo(existing).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All));
                Assert.Empty(Directory.EnumerateFileSystemEntries(existing));
            }
            var existingFile = Path.Combine(existing, "lock");
            File.WriteAllText(existingFile, "preserved");
            var fileBefore = new FileInfo(existingFile).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
            using (RuntimeOwnedFileSystem.CreateFile(existingFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None)) { }
            Assert.Equal(fileBefore, new FileInfo(existingFile).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All));
            Assert.Equal("preserved", File.ReadAllText(existingFile));

            foreach (var entry in new[] { RuntimeLocalState.LeaseFileName, RuntimeStateDescriptor.ResetReceiptDirectory })
            {
                var foreignRoot = Path.Combine(root, $"foreign-{entry}");
                RuntimeLocalState.EnsureInitialized(foreignRoot);
                var foreignPath = Path.Combine(foreignRoot, entry);
                FileSystemSecurity security;
                if (entry == RuntimeStateDescriptor.ResetReceiptDirectory)
                {
                    Directory.CreateDirectory(foreignPath);
                    security = new DirectoryInfo(foreignPath).GetAccessControl();
                }
                else
                {
                    File.WriteAllText(foreignPath, "preserved-lease");
                    security = new FileInfo(foreignPath).GetAccessControl();
                }
                if (!user.Equals(security.GetOwner(typeof(SecurityIdentifier))))
                {
                    var sddl = security.GetSecurityDescriptorSddlForm(AccessControlSections.All);
                    var rejected = await Assert.ThrowsAsync<InvalidDataException>(() => RuntimeStateReset.ResetAsync(TimeSpan.Zero, foreignRoot));
                    Assert.Contains("not owned by the current Windows user", rejected.Message, StringComparison.Ordinal);
                    var after = entry == RuntimeStateDescriptor.ResetReceiptDirectory
                        ? (FileSystemSecurity)new DirectoryInfo(foreignPath).GetAccessControl()
                        : new FileInfo(foreignPath).GetAccessControl();
                    Assert.Equal(sddl, after.GetSecurityDescriptorSddlForm(AccessControlSections.All));
                    if (entry == RuntimeLocalState.LeaseFileName)
                    {
                        Assert.Equal("preserved-lease", File.ReadAllText(foreignPath));
                        Assert.False(Directory.Exists(Path.Combine(foreignRoot, RuntimeStateDescriptor.ResetReceiptDirectory)));
                    }
                    else
                    {
                        Assert.Empty(Directory.EnumerateFileSystemEntries(foreignPath));
                        Assert.False(File.Exists(Path.Combine(foreignRoot, RuntimeLocalState.LeaseFileName)));
                    }
                }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task Reset_deletes_inherited_only_execution_runtime_descendants_without_stranding_access()
    {
        var root = CreateTempDirectory();
        var runtimeRoot = Path.Combine(root, "runtime");
        var tombstones = Path.Combine(runtimeRoot, RuntimeStateDescriptor.ExecutionRuntimeTombstonesDirectory);
        var marks = Path.Combine(tombstones, "marks");
        var nested = Path.Combine(marks, "nested");
        var mark = Path.Combine(nested, "mark.json");
        using var identity = WindowsIdentity.GetCurrent();
        var user = Assert.IsType<SecurityIdentifier>(identity.User);
        try
        {
            RuntimeLocalState.EnsureInitialized(runtimeRoot);
            RuntimeOwnedFileSystem.CreateDirectory(tombstones);
            Directory.CreateDirectory(nested);
            File.WriteAllText(mark, "derived");
            foreach (var path in new[] { marks, nested, mark })
            {
                var directory = path != mark;
                // Author only the owner of these freshly created fixture entries.
                // Their DACLs must remain inherited-only, including on elevated runners.
                FileSystemSecurity ownerOnly = directory
                    ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner)
                    : new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
                ownerOnly.SetOwner(user);
                if (directory) new DirectoryInfo(path).SetAccessControl((DirectorySecurity)ownerOnly);
                else new FileInfo(path).SetAccessControl((FileSecurity)ownerOnly);
                FileSystemSecurity security = directory
                    ? new DirectoryInfo(path).GetAccessControl()
                    : new FileInfo(path).GetAccessControl();
                Assert.Equal(user, security.GetOwner(typeof(SecurityIdentifier)));
                Assert.False(security.AreAccessRulesProtected);
                var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>().ToArray();
                Assert.NotEmpty(rules);
                Assert.All(rules, rule => Assert.True(rule.IsInherited));
            }
            File.SetAttributes(mark, File.GetAttributes(mark) | FileAttributes.ReadOnly);
            var rootIdentity = RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(runtimeRoot);

            var reset = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot);

            Assert.True(reset.Success, JsonSerializer.Serialize(reset.Categories));
            Assert.False(Directory.Exists(tombstones));
            Assert.Equal(rootIdentity, RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(runtimeRoot));
            Assert.NotNull(reset.ReceiptRelativePath);
            AssertCompletedReceipt(runtimeRoot, reset.ReceiptRelativePath);
        }
        finally
        {
            // A regression must report the reset assertion, not strand this known
            // fixture's inherited-only children and replace it with a cleanup error.
            if (Directory.Exists(tombstones))
            {
                var security = new DirectoryInfo(tombstones).GetAccessControl(AccessControlSections.Owner);
                Assert.Equal(user, security.GetOwner(typeof(SecurityIdentifier)));
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(tombstones).SetAccessControl(security);
            }
            if (File.Exists(mark)) File.SetAttributes(mark, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Nonempty_roots_without_compatible_metadata_are_rejected_without_touching_legacy_data()
    {
        var root = CreateTempDirectory();
        var runtimeRoot = Path.Combine(root, "runtime", "v2");
        var appRoot = Path.Combine(root, "app", "v1");
        Directory.CreateDirectory(runtimeRoot);
        Directory.CreateDirectory(appRoot);
        File.WriteAllText(Path.Combine(runtimeRoot, "legacy.json"), "legacy-runtime");
        File.WriteAllText(Path.Combine(appRoot, "legacy.json"), "legacy-app");

        Assert.Throws<InvalidDataException>(() => RuntimeLocalState.EnsureInitialized(runtimeRoot));
        Assert.Throws<InvalidDataException>(() => AppLocalState.EnsureInitialized(appRoot));
        Assert.Equal("legacy-runtime", File.ReadAllText(Path.Combine(runtimeRoot, "legacy.json")));
        Assert.Equal("legacy-app", File.ReadAllText(Path.Combine(appRoot, "legacy.json")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Incompatible_metadata_blocks_startup_and_reset_without_deletion(int schemaVersion)
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var schemaPath = Path.Combine(runtimeRoot, "schema.json");
        File.WriteAllText(schemaPath, JsonSerializer.Serialize(new { product = "Sunder", api = "sunder.runtime.local-state", schemaVersion }));
        var markerPath = Path.Combine(runtimeRoot, "catalog", "installed-packages.json");
        Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
        File.WriteAllText(markerPath, "keep");

        Assert.Throws<InvalidDataException>(() => RuntimeLocalState.EnsureInitialized(runtimeRoot));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));
        Assert.Equal("keep", File.ReadAllText(markerPath));
    }

    [Fact]
    public async Task Reset_deletes_only_derived_paths_preserves_user_state_and_is_idempotent()
    {
        var root = CreateTempDirectory();
        var runtimeRoot = Path.Combine(root, "runtime", "v2");
        var legacyRoot = Path.Combine(root, "runtime", "packages");
        const string stageId = "11111111111111111111111111111111";
        const string orphanId = "22222222222222222222222222222222";
        const string transferId = "33333333333333333333333333333333";
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        Directory.CreateDirectory(Path.Combine(runtimeRoot, "catalog"));
        File.WriteAllText(Path.Combine(runtimeRoot, "catalog", "installed-packages.json"), "state");
        File.WriteAllText(Path.Combine(runtimeRoot, "catalog", "rpc-permissions.json"), "capability-decisions");
        Directory.CreateDirectory(Path.Combine(runtimeRoot, "installed", "demo", "1.0.0"));
        File.WriteAllText(Path.Combine(runtimeRoot, "installed", "demo", "1.0.0", "payload"), "installed");
        var staging = Path.Combine(runtimeRoot, "staging", stageId);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "derived"), "derived");
        var transaction = Path.Combine(runtimeRoot, "transactions", stageId);
        Directory.CreateDirectory(Path.Combine(transaction, "backups", "0000"));
        File.WriteAllText(Path.Combine(transaction, "journal.json"), "journal");
        File.WriteAllText(Path.Combine(transaction, "backups", "0000", "payload"), "backup");
        var tombstone = Path.Combine(runtimeRoot, "tombstones", $"{stageId}-0000");
        Directory.CreateDirectory(tombstone);
        File.WriteAllText(Path.Combine(tombstone, "payload"), "tombstone");
        var orphan = Path.Combine(runtimeRoot, "tombstones", $"orphan-{orphanId}");
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "payload"), "orphan");
        var transfer = Path.Combine(runtimeRoot, "transfers", $"{transferId}.sunderpkg");
        Directory.CreateDirectory(Path.GetDirectoryName(transfer)!);
        File.WriteAllText(transfer, "transfer");
        var cacheRevision = Path.Combine(runtimeRoot, "cache", "package-ui-snapshots", "r2");
        Directory.CreateDirectory(Path.Combine(cacheRevision, "objects"));
        File.WriteAllText(Path.Combine(cacheRevision, "objects", "snapshot"), "cache");
        var imports = Directory.CreateDirectory(Path.Combine(runtimeRoot, "cache", "development-import-authority", "v1"));
        var evidence = Path.Combine(imports.FullName, new string('a', 64) + ".json");
        File.WriteAllText(evidence, "receipt");
        File.WriteAllText(evidence + ".lock", "");
        File.WriteAllText(evidence + $".tmp-{Guid.NewGuid():N}", "interrupted");
        var packageFiles = Path.Combine(runtimeRoot, "package-data", "demo", "files");
        Directory.CreateDirectory(packageFiles);
        File.WriteAllText(Path.Combine(packageFiles, "ordinary.key"), "package-owned-data");
        var packageData = Path.Combine(runtimeRoot, "package-data", "demo", "data");
        Directory.CreateDirectory(packageData);
        File.WriteAllText(Path.Combine(packageData, "settings.json"), "settings");
        File.WriteAllText(Path.Combine(packageData, "secrets.json"), "secrets");
        var packageWorkspace = Path.Combine(runtimeRoot, "package-data", "demo", "workspace");
        Directory.CreateDirectory(packageWorkspace);
        File.WriteAllText(Path.Combine(packageWorkspace, "workspace.db"), "workspace");
        var packageLogs = Path.Combine(runtimeRoot, "package-data", "demo", "logs");
        Directory.CreateDirectory(packageLogs);
        File.WriteAllText(Path.Combine(packageLogs, "runtime.log"), "evidence");
        var credentials = Path.Combine(runtimeRoot, "credentials", "registry");
        Directory.CreateDirectory(credentials);
        File.WriteAllText(Path.Combine(credentials, "credentials.enc.json"), "credentials");
        File.WriteAllText(Path.Combine(runtimeRoot, "connection.json"), "connection");
        Directory.CreateDirectory(legacyRoot);
        File.WriteAllText(Path.Combine(legacyRoot, "installed-packages.json"), "legacy");

        var first = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot);
        var second = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot);

        Assert.True(first.Success);
        Assert.True(second.Success);
        var resetPaths = first.Categories.SelectMany(category => category.RelativePaths ?? []).ToArray();
        Assert.Contains("installed/demo/1.0.0", resetPaths);
        Assert.Contains($"staging/{stageId}", resetPaths);
        Assert.Contains($"transactions/{stageId}", resetPaths);
        Assert.Contains("cache/package-ui-snapshots/r2", resetPaths);
        Assert.Contains("cache/development-import-authority/v1", resetPaths);
        Assert.False(Directory.Exists(imports.FullName));
        Assert.DoesNotContain("installed", resetPaths);
        Assert.DoesNotContain("transactions", resetPaths);
        Assert.True(Directory.Exists(runtimeRoot));
        Assert.False(File.Exists(Path.Combine(runtimeRoot, "catalog", "installed-packages.json")));
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, "installed", "demo", "1.0.0")));
        Assert.False(Directory.Exists(staging));
        Assert.False(File.Exists(Path.Combine(transaction, "journal.json")));
        Assert.False(Directory.Exists(Path.Combine(transaction, "backups")));
        Assert.False(Directory.Exists(tombstone));
        Assert.False(Directory.Exists(orphan));
        Assert.False(File.Exists(transfer));
        Assert.False(Directory.Exists(cacheRevision));
        Assert.False(File.Exists(Path.Combine(runtimeRoot, "connection.json")));
        Assert.Equal("capability-decisions", File.ReadAllText(Path.Combine(runtimeRoot, "catalog", "rpc-permissions.json")));
        Assert.Equal("package-owned-data", File.ReadAllText(Path.Combine(packageFiles, "ordinary.key")));
        Assert.Equal("settings", File.ReadAllText(Path.Combine(packageData, "settings.json")));
        Assert.Equal("secrets", File.ReadAllText(Path.Combine(packageData, "secrets.json")));
        Assert.Equal("workspace", File.ReadAllText(Path.Combine(packageWorkspace, "workspace.db")));
        Assert.Equal("evidence", File.ReadAllText(Path.Combine(packageLogs, "runtime.log")));
        Assert.Equal("credentials", File.ReadAllText(Path.Combine(credentials, "credentials.enc.json")));
        Assert.NotNull(first.ReceiptRelativePath);
        Assert.NotNull(second.ReceiptRelativePath);
        Assert.True(File.Exists(Path.Combine(runtimeRoot, first.ReceiptRelativePath!)));
        Assert.True(File.Exists(Path.Combine(runtimeRoot, second.ReceiptRelativePath!)));
        AssertCompletedReceipt(runtimeRoot, first.ReceiptRelativePath!);
        AssertCompletedReceipt(runtimeRoot, second.ReceiptRelativePath!);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(runtimeRoot, "reset-receipts"), "*.tmp"));
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(legacyRoot, "installed-packages.json")));
    }

    [Fact]
    public async Task Startup_cache_reset_deletes_only_reviewed_cache_revisions()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var installed = Path.Combine(runtimeRoot, "installed", "demo", "1.0.0", "payload");
        var packageData = Path.Combine(runtimeRoot, "package-data", "demo", "data", "settings.json");
        var executionRuntime = Path.Combine(runtimeRoot, "execution-runtimes", "roots", "sha256", "keep");
        var executionRuntimeHealth = Path.Combine(runtimeRoot, "execution-runtimes", "health", "runtime.json");
        var credential = Path.Combine(runtimeRoot, "credentials", "registry", "credentials.enc.json");
        var transfer = Path.Combine(runtimeRoot, "transfers", $"{Guid.NewGuid():N}.sunderpkg");
        const string imports = "cache/development-import-authority/v1";
        var evidence = Path.Combine(runtimeRoot, imports, new string('b', 64) + ".json");
        foreach (var path in new[] { installed, packageData, executionRuntime, executionRuntimeHealth, credential, transfer, evidence, evidence + ".lock" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "keep");
        }
        Directory.CreateDirectory(Path.Combine(runtimeRoot, "catalog"));
        File.WriteAllText(Path.Combine(runtimeRoot, "catalog", "installed-packages.json"), "keep");
        File.WriteAllText(Path.Combine(runtimeRoot, "connection.json"), "keep");
        var snapshotRevision = Path.Combine(runtimeRoot, "cache", "package-ui-snapshots", "r2");
        Directory.CreateDirectory(Path.Combine(snapshotRevision, "objects"));
        File.WriteAllText(Path.Combine(snapshotRevision, "objects", "snapshot"), "cache");
        var sourceRoot = Path.Combine(CreateTempDirectory(), "projection-source");
        Directory.CreateDirectory(sourceRoot);
        var sourceFile = Path.Combine(sourceRoot, "app.bin");
        File.WriteAllText(sourceFile, "app");
        var sourceBytes = await File.ReadAllBytesAsync(sourceFile);
        var projectionCache = new PackageProjectionCache(runtimeRoot);
        await using (var projection = await projectionCache.GetOrBuildAndLeaseAsync(
                         new PackageProjectionRequest(
                             sourceRoot,
                             "demo",
                             Convert.ToHexStringLower(SHA256.HashData("source"u8)),
                             PackageProjectionRole.App,
                             PackageProjectionCache.DefaultRulesIdentity,
                             ["app/test"],
                             [new PackageProjectionSourceFile(
                                 "app.bin",
                                 "app.bin",
                                 Convert.ToHexStringLower(SHA256.HashData(sourceBytes)),
                                 sourceBytes.LongLength)],
                             ["app.bin"]),
                         new PackageProjectionOwner("test", Guid.NewGuid(), "demo", "generation")))
        {
            Assert.True(Directory.Exists(projection.RootPath));
        }

        var first = await RuntimeStateReset.ResetStartupCacheAsync(TimeSpan.Zero, runtimeRoot);
        var second = await RuntimeStateReset.ResetStartupCacheAsync(TimeSpan.Zero, runtimeRoot);

        Assert.True(first.Success);
        Assert.True(second.Success);
        var category = Assert.Single(first.Categories);
        Assert.Equal("startup-cache", category.Category);
        var resetPaths = Assert.IsAssignableFrom<IReadOnlyList<string>>(category.RelativePaths);
        Assert.Contains("cache/package-ui-snapshots/r2", resetPaths);
        Assert.Contains("cache/package-projections/r1", resetPaths);
        Assert.Contains("execution-runtimes/health", resetPaths);
        Assert.DoesNotContain(imports, resetPaths);
        Assert.Equal("keep", File.ReadAllText(evidence));
        Assert.Equal("keep", File.ReadAllText(evidence + ".lock"));
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtimeRoot, first.ReceiptRelativePath!)));
        Assert.Contains(imports, receipt.RootElement.GetProperty("preservedPaths").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal("already-empty", Assert.Single(second.Categories).Status);
        Assert.False(Directory.Exists(snapshotRevision));
        Assert.False(Directory.Exists(projectionCache.RootPath));
        var coordinationPath = Path.Combine(
            runtimeRoot,
            RuntimeStateDescriptor.PackageProjectionCacheCoordinationFile.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(coordinationPath));
        Assert.DoesNotContain(
            RuntimeStateDescriptor.PackageProjectionCacheCoordinationFile,
            resetPaths);
        Assert.All(
            new[] { installed, packageData, executionRuntime, credential, transfer },
            path => Assert.True(File.Exists(path)));
        Assert.False(File.Exists(executionRuntimeHealth));
        Assert.True(File.Exists(Path.Combine(runtimeRoot, "catalog", "installed-packages.json")));
        Assert.True(File.Exists(Path.Combine(runtimeRoot, "connection.json")));
        AssertCompletedReceipt(runtimeRoot, first.ReceiptRelativePath!);
    }

    [Fact]
    public async Task Startup_cache_reset_refuses_a_live_projection_lease()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        var sourceRoot = Path.Combine(CreateTempDirectory(), "projection-source");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        Directory.CreateDirectory(sourceRoot);
        var sourceFile = Path.Combine(sourceRoot, "app.bin");
        File.WriteAllText(sourceFile, "app");
        var sourceBytes = await File.ReadAllBytesAsync(sourceFile);
        var projectionCache = new PackageProjectionCache(runtimeRoot);
        await using var projection = await projectionCache.GetOrBuildAndLeaseAsync(
            new PackageProjectionRequest(
                sourceRoot,
                "demo",
                Convert.ToHexStringLower(SHA256.HashData("source"u8)),
                PackageProjectionRole.App,
                PackageProjectionCache.DefaultRulesIdentity,
                ["app/test"],
                [new PackageProjectionSourceFile(
                    "app.bin",
                    "app.bin",
                    Convert.ToHexStringLower(SHA256.HashData(sourceBytes)),
                    sourceBytes.LongLength)],
                ["app.bin"]),
            new PackageProjectionOwner("test", Guid.NewGuid(), "demo", "generation"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RuntimeStateReset.ResetStartupCacheAsync(TimeSpan.Zero, runtimeRoot));

        Assert.Contains("live App or Runtime lease", exception.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(projection.RootPath));
    }

    [Fact]
    public async Task Reset_refuses_unknown_root_entries_before_deleting_known_state()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        Directory.CreateDirectory(Path.Combine(runtimeRoot, "catalog"));
        var catalogPath = Path.Combine(runtimeRoot, "catalog", "installed-packages.json");
        File.WriteAllText(catalogPath, "state");
        var staleSchemaTemp = Path.Combine(runtimeRoot, ".schema.json.interrupted.tmp");
        File.WriteAllText(staleSchemaTemp, "stale");
        var unknownPath = Path.Combine(runtimeRoot, "unknown-user-data");
        File.WriteAllText(unknownPath, "keep");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));

        Assert.Contains("unclassified", exception.Message, StringComparison.Ordinal);
        Assert.Equal("state", File.ReadAllText(catalogPath));
        Assert.Equal("keep", File.ReadAllText(unknownPath));
        Assert.Equal("stale", File.ReadAllText(staleSchemaTemp));
        Assert.False(File.Exists(Path.Combine(runtimeRoot, "runtime.lock")));
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, "reset-receipts")));
    }

    [Fact]
    public async Task Reset_refuses_noncanonical_root_entry_casing_without_mutation()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var noncanonicalPath = Path.Combine(runtimeRoot, "CACHE");
        Directory.CreateDirectory(noncanonicalPath);
        File.WriteAllText(Path.Combine(noncanonicalPath, "keep"), "keep");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));

        Assert.Equal("keep", File.ReadAllText(Path.Combine(noncanonicalPath, "keep")));
        Assert.False(File.Exists(Path.Combine(runtimeRoot, RuntimeLocalState.LeaseFileName)));
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, RuntimeStateDescriptor.ResetReceiptDirectory)));
    }

    [Theory]
    [InlineData("catalog/unreviewed.json", false)]
    [InlineData("installed/not-valid!/1.0.0", true)]
    [InlineData("installed/demo/not-a-version", true)]
    [InlineData("staging/not-a-guid", true)]
    [InlineData("transactions/11111111111111111111111111111111/notes.txt", false)]
    [InlineData("tombstones/not-a-tombstone", true)]
    [InlineData("transfers/unrecognized.bin", false)]
    [InlineData("cache/unreviewed", true)]
    [InlineData("cache/package-ui-snapshots/r999", true)]
    [InlineData("cache/package-projections/r999", true)]
    [InlineData("cache/development-import-authority/v2", true)]
    [InlineData("cache/development-import-authority/v1/unreviewed.json", false)]
    [InlineData("cache/development-import-authority/v1/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.json.bak", false)]
    [InlineData("cache/development-import-authority/v1/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.json", true)]
    public async Task Reset_refuses_unknown_nested_names_without_mutation(string relativePath, bool directory)
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        Directory.CreateDirectory(Path.Combine(runtimeRoot, "catalog"));
        var catalogPath = Path.Combine(runtimeRoot, "catalog", "installed-packages.json");
        File.WriteAllText(catalogPath, "state");
        var unknownPath = Path.Combine(runtimeRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(directory ? unknownPath : Path.GetDirectoryName(unknownPath)!);
        if (!directory)
        {
            File.WriteAllText(unknownPath, "keep");
        }
        var staleSchemaTemp = Path.Combine(runtimeRoot, ".schema.json.interrupted.tmp");
        File.WriteAllText(staleSchemaTemp, "stale");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));

        Assert.Equal("state", File.ReadAllText(catalogPath));
        Assert.True(Path.Exists(unknownPath));
        Assert.Equal("stale", File.ReadAllText(staleSchemaTemp));
        Assert.False(File.Exists(Path.Combine(runtimeRoot, "runtime.lock")));
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, "reset-receipts")));
    }

    [Sunder.Core.TestSupport.SymbolicLinkFact(directory: true)]
    public async Task Reset_refuses_root_reparse_point_without_mutating_target()
    {
        var root = CreateTempDirectory();
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "runtime-link");
        RuntimeLocalState.EnsureInitialized(target);
        var staleSchemaTemp = Path.Combine(target, ".schema.json.interrupted.tmp");
        File.WriteAllText(staleSchemaTemp, "stale");
        Directory.CreateSymbolicLink(link, target);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, link));

        Assert.Contains("symbolic link or reparse-point", exception.Message, StringComparison.Ordinal);
        Assert.Equal("stale", File.ReadAllText(staleSchemaTemp));
        Assert.False(File.Exists(Path.Combine(target, "runtime.lock")));
        Assert.False(Directory.Exists(Path.Combine(target, "reset-receipts")));
    }

    [Sunder.Core.TestSupport.SymbolicLinkFact(directory: true)]
    public async Task Reset_refuses_existing_root_beneath_reparse_ancestor_without_mutation()
    {
        var root = CreateTempDirectory();
        var targetAncestor = Path.Combine(root, "target");
        var targetRoot = Path.Combine(targetAncestor, "runtime", "v2");
        var linkAncestor = Path.Combine(root, "runtime-link");
        RuntimeLocalState.EnsureInitialized(targetRoot);
        var staleSchemaTemp = Path.Combine(targetRoot, ".schema.json.interrupted.tmp");
        File.WriteAllText(staleSchemaTemp, "stale");
        Directory.CreateSymbolicLink(linkAncestor, targetAncestor);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(
                TimeSpan.Zero,
                Path.Combine(linkAncestor, "runtime", "v2")));

        Assert.Contains(linkAncestor, exception.Message, StringComparison.Ordinal);
        Assert.Equal("stale", File.ReadAllText(staleSchemaTemp));
        Assert.False(File.Exists(Path.Combine(targetRoot, "runtime.lock")));
        Assert.False(Directory.Exists(Path.Combine(targetRoot, "reset-receipts")));
    }

    [Sunder.Core.TestSupport.SymbolicLinkFact(directory: true)]
    public async Task Reset_refuses_nonexistent_root_beneath_reparse_ancestor_without_creation()
    {
        var root = CreateTempDirectory();
        var targetAncestor = Path.Combine(root, "target");
        var linkAncestor = Path.Combine(root, "runtime-link");
        Directory.CreateDirectory(targetAncestor);
        Directory.CreateSymbolicLink(linkAncestor, targetAncestor);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(
                TimeSpan.Zero,
                Path.Combine(linkAncestor, "runtime", "v2")));

        Assert.Contains(linkAncestor, exception.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetAncestor));
    }

    [MacOsFact]
    [SupportedOSPlatform("macos")]
    public async Task Reset_allows_trusted_macos_var_alias()
    {
        // This case qualifies the real system alias, even if TMPDIR is elsewhere.
        Assert.Equal("/private/var", Directory.ResolveLinkTarget("/var", returnFinalTarget: true)?.FullName);
        var leaf = $"sunder-reset-{Guid.NewGuid():N}";
        var physicalRoot = Path.Combine("/private/var/tmp", leaf);
        var aliasRoot = Path.Combine("/var/tmp", leaf);
        Directory.CreateDirectory(physicalRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            RuntimeLocalState.EnsureInitialized(physicalRoot);
            var marker = Path.Combine(physicalRoot, ".schema.json.interrupted.tmp");
            File.WriteAllText(marker, "stale");

            var result = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, aliasRoot);
            Assert.True(result.Success);
            Assert.False(File.Exists(marker));

            // Only the system prefix is trusted. Resolving an entire path
            // here would hide a descendant link from state validation.
            var target = Directory.CreateDirectory(Path.Combine(physicalRoot, "outside"));
            Directory.CreateSymbolicLink(Path.Combine(physicalRoot, "redirect"), target.FullName);
            var redirected = Path.Combine(aliasRoot, "redirect", "new");
            Assert.Throws<InvalidDataException>(() => RuntimeOwnedFileSystem.ExpandMacOsSystemAlias(redirected));
            Assert.Empty(target.EnumerateFileSystemInfos());
        }
        finally
        {
            if (Directory.Exists(physicalRoot)) Directory.Delete(physicalRoot, recursive: true);
        }
    }

    [Sunder.Core.TestSupport.SymbolicLinkFact(directory: true)]
    public async Task Reset_refuses_reparse_root_entry_without_mutating_target()
    {
        var root = CreateTempDirectory();
        var runtimeRoot = Path.Combine(root, "runtime", "v2");
        var outside = Path.Combine(root, "outside");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        Directory.CreateDirectory(outside);
        var marker = Path.Combine(outside, "keep.txt");
        File.WriteAllText(marker, "keep");
        Directory.CreateSymbolicLink(Path.Combine(runtimeRoot, "installed"), outside);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));

        Assert.Equal("keep", File.ReadAllText(marker));
        Assert.False(File.Exists(Path.Combine(runtimeRoot, "runtime.lock")));
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, "reset-receipts")));
    }

    [Sunder.Core.TestSupport.SymbolicLinkFact(directory: true)]
    public async Task Reset_refuses_nested_reparse_point_without_mutating_target()
    {
        var root = CreateTempDirectory();
        var runtimeRoot = Path.Combine(root, "runtime", "v2");
        var outside = Path.Combine(root, "outside");
        var installedVersion = Path.Combine(runtimeRoot, "installed", "demo", "1.0.0");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        Directory.CreateDirectory(installedVersion);
        Directory.CreateDirectory(outside);
        var marker = Path.Combine(outside, "keep.txt");
        File.WriteAllText(marker, "keep");
        Directory.CreateSymbolicLink(Path.Combine(installedVersion, "linked-payload"), outside);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));

        Assert.Equal("keep", File.ReadAllText(marker));
        Assert.True(Directory.Exists(installedVersion));
        Assert.False(File.Exists(Path.Combine(runtimeRoot, RuntimeLocalState.LeaseFileName)));
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, RuntimeStateDescriptor.ResetReceiptDirectory)));
    }

    [Fact]
    public async Task Reset_initializes_existing_empty_root_and_writes_completed_receipt()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        Directory.CreateDirectory(runtimeRoot);

        var result = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot);

        Assert.True(result.Success);
        Assert.All(result.Categories, category => Assert.Equal("already-empty", category.Status));
        AssertSchema(Path.Combine(runtimeRoot, "schema.json"), "sunder.runtime.local-state");
        Assert.NotNull(result.ReceiptRelativePath);
        AssertCompletedReceipt(runtimeRoot, result.ReceiptRelativePath!);
        RuntimeLocalState.Validate(runtimeRoot);
    }

    [Fact]
    public async Task Reset_initializes_nonexistent_root_and_writes_completed_receipt()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        Assert.False(Path.Exists(runtimeRoot));

        var result = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot);

        Assert.True(result.Success);
        AssertSchema(Path.Combine(runtimeRoot, "schema.json"), "sunder.runtime.local-state");
        Assert.NotNull(result.ReceiptRelativePath);
        AssertCompletedReceipt(runtimeRoot, result.ReceiptRelativePath!);
        RuntimeLocalState.Validate(runtimeRoot);
    }

    [Fact]
    public async Task Reset_deletes_reviewed_durable_json_crash_temporaries()
    {
        const string transactionId = "11111111111111111111111111111111";
        const string catalogTempName = "installed-packages.json.tmp-22222222222222222222222222222222";
        const string journalTempName = "journal.json.tmp-33333333333333333333333333333333";
        const string schemaTempName = ".schema.json.interrupted.tmp";
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var catalogTemp = Path.Combine(runtimeRoot, "catalog", catalogTempName);
        Directory.CreateDirectory(Path.GetDirectoryName(catalogTemp)!);
        File.WriteAllText(catalogTemp, "catalog-temp");
        var journalTemp = Path.Combine(runtimeRoot, "transactions", transactionId, journalTempName);
        Directory.CreateDirectory(Path.GetDirectoryName(journalTemp)!);
        File.WriteAllText(journalTemp, "journal-temp");
        var schemaTemp = Path.Combine(runtimeRoot, schemaTempName);
        File.WriteAllText(schemaTemp, "schema-temp");

        var result = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot);

        var resetPaths = result.Categories.SelectMany(category => category.RelativePaths ?? []).ToArray();
        Assert.True(result.Success);
        Assert.Contains($"catalog/{catalogTempName}", resetPaths);
        Assert.Contains($"transactions/{transactionId}", resetPaths);
        Assert.Contains(schemaTempName, resetPaths);
        Assert.False(File.Exists(catalogTemp));
        Assert.False(File.Exists(journalTemp));
        Assert.False(File.Exists(schemaTemp));
        Assert.False(Directory.Exists(Path.GetDirectoryName(journalTemp)));
    }

    [Fact]
    public async Task Reset_refuses_rpc_permission_crash_temporary_without_mutation()
    {
        const string temporaryName = "rpc-permissions.json.tmp-11111111111111111111111111111111";
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var temporaryPath = Path.Combine(runtimeRoot, "catalog", temporaryName);
        Directory.CreateDirectory(Path.GetDirectoryName(temporaryPath)!);
        File.WriteAllText(temporaryPath, "keep");
        var staleSchemaTemp = Path.Combine(runtimeRoot, ".schema.json.interrupted.tmp");
        File.WriteAllText(staleSchemaTemp, "stale");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));

        Assert.Equal("keep", File.ReadAllText(temporaryPath));
        Assert.Equal("stale", File.ReadAllText(staleSchemaTemp));
        Assert.False(File.Exists(Path.Combine(runtimeRoot, "runtime.lock")));
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, "reset-receipts")));
    }

    [Fact]
    public async Task Reset_rejects_locked_runtime_root()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        await using var lease = new FileStream(
            Path.Combine(runtimeRoot, RuntimeLocalState.LeaseFileName),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));
        Assert.True(File.Exists(Path.Combine(runtimeRoot, "schema.json")));
    }

    [Fact]
    public async Task Reset_pre_cancelled_does_not_create_runtime_root()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "missing", "runtime", "v2");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot, cancellation.Token));

        Assert.False(Directory.Exists(runtimeRoot));
    }

    [Fact]
    public async Task Reset_preserves_credentials_without_interpreting_key_files()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var credentials = Path.Combine(runtimeRoot, "credentials");
        Directory.CreateDirectory(credentials);
        var registryCredentials = Path.Combine(credentials, "registry");
        Directory.CreateDirectory(registryCredentials);
        var keyPath = Path.Combine(registryCredentials, "credentials.enc.json.key");
        File.WriteAllText(keyPath, "not-json");

        var result = await RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot);

        Assert.True(result.Success);
        Assert.Equal("not-json", File.ReadAllText(keyPath));
    }

    [Fact]
    public async Task Reset_refuses_hard_linked_deletion_file_before_receipt()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var preservedPath = Path.Combine(runtimeRoot, "package-data", "demo", "files", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(preservedPath)!);
        File.WriteAllText(preservedPath, "keep");
        var transferPath = Path.Combine(
            runtimeRoot,
            "transfers",
            $"{Guid.NewGuid():N}.download");
        Directory.CreateDirectory(Path.GetDirectoryName(transferPath)!);
        if (!TryCreateHardLink(preservedPath, transferPath))
        {
            throw new IOException(
                "Could not create the hard-link reset fixture.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        UnixFileMode? preservedMode = null;
        if (!OperatingSystem.IsWindows())
        {
            preservedMode = File.GetUnixFileMode(preservedPath);
        }

        await Assert.ThrowsAsync<InvalidDataException>(
            () => RuntimeStateReset.ResetAsync(TimeSpan.Zero, runtimeRoot));

        Assert.Equal("keep", File.ReadAllText(preservedPath));
        Assert.Equal("keep", File.ReadAllText(transferPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(preservedMode, File.GetUnixFileMode(preservedPath));
        }
        Assert.False(Directory.Exists(Path.Combine(runtimeRoot, RuntimeStateDescriptor.ResetReceiptDirectory)));
    }

    [UnixFact]
    public void Runtime_owned_mutation_refuses_a_different_mount_identity()
    {
        var root = CreateTempDirectory();

        Assert.Throws<InvalidDataException>(() =>
            RuntimeOwnedFileSystem.ValidateMutableDirectory(root, "/dev"));
    }

    [Fact]
    public async Task Reset_terminalizes_receipt_when_post_start_work_fails()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);

        await Assert.ThrowsAsync<IOException>(() => RuntimeStateReset.ResetAsync(
            TimeSpan.Zero,
            runtimeRoot,
            afterStarted: () => throw new IOException("Injected post-start failure.")));

        var receiptPath = Assert.Single(Directory.EnumerateFiles(
            Path.Combine(runtimeRoot, RuntimeStateDescriptor.ResetReceiptDirectory),
            "*.json"));
        using var receipt = JsonDocument.Parse(File.ReadAllText(receiptPath));
        Assert.Equal("partial", receipt.RootElement.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, receipt.RootElement.GetProperty("completedAtUtc").ValueKind);
        Assert.All(
            receipt.RootElement.GetProperty("categories").EnumerateArray(),
            category => Assert.Equal("partial", category.GetProperty("status").GetString()));
    }

    [UnixFact]
    public async Task Reset_refuses_replaced_bound_root_after_started_receipt()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        var movedRoot = runtimeRoot + "-moved";
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var expectedIdentity = RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(runtimeRoot);
        var replacementTransfer = Path.Combine(runtimeRoot, "transfers", $"{Guid.NewGuid():N}.download");

        await Assert.ThrowsAsync<AggregateException>(() => RuntimeStateReset.ResetAsync(
            TimeSpan.Zero,
            runtimeRoot,
            afterStarted: () =>
            {
                Directory.Move(runtimeRoot, movedRoot);
                RuntimeLocalState.EnsureInitialized(runtimeRoot);
                Directory.CreateDirectory(Path.GetDirectoryName(replacementTransfer)!);
                File.WriteAllText(replacementTransfer, "replacement");
            },
            expectedRootIdentity: expectedIdentity));

        Assert.Equal("replacement", File.ReadAllText(replacementTransfer));
        var startedReceipt = Assert.Single(Directory.EnumerateFiles(
            Path.Combine(movedRoot, RuntimeStateDescriptor.ResetReceiptDirectory),
            "*.json"));
        using var receipt = JsonDocument.Parse(File.ReadAllText(startedReceipt));
        Assert.Equal("started", receipt.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Reset_refuses_replaced_planned_subtree_after_started_receipt()
    {
        var runtimeRoot = Path.Combine(CreateTempDirectory(), "runtime", "v2");
        RuntimeLocalState.EnsureInitialized(runtimeRoot);
        var versionRoot = Path.Combine(runtimeRoot, "installed", "demo", "1.0.0");
        Directory.CreateDirectory(versionRoot);
        File.WriteAllText(Path.Combine(versionRoot, "delete.txt"), "delete");
        var preservedRoot = Path.Combine(runtimeRoot, "package-data", "demo", "preserved");
        Directory.CreateDirectory(preservedRoot);
        var preservedMarker = Path.Combine(preservedRoot, "keep.txt");
        File.WriteAllText(preservedMarker, "keep");
        var movedVersionRoot = Path.Combine(runtimeRoot, "package-data", "demo", "original-version");

        await Assert.ThrowsAsync<InvalidDataException>(() => RuntimeStateReset.ResetAsync(
            TimeSpan.Zero,
            runtimeRoot,
            afterStarted: () =>
            {
                Directory.Move(versionRoot, movedVersionRoot);
                Directory.Move(preservedRoot, versionRoot);
            }));

        Assert.Equal("keep", File.ReadAllText(Path.Combine(versionRoot, "keep.txt")));
        Assert.Equal("delete", File.ReadAllText(Path.Combine(movedVersionRoot, "delete.txt")));
        var receiptPath = Assert.Single(Directory.EnumerateFiles(
            Path.Combine(runtimeRoot, RuntimeStateDescriptor.ResetReceiptDirectory),
            "*.json"));
        using var receipt = JsonDocument.Parse(File.ReadAllText(receiptPath));
        Assert.Equal("partial", receipt.RootElement.GetProperty("status").GetString());
    }

    private static void AssertSchema(string path, string api)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("Sunder", document.RootElement.GetProperty("product").GetString());
        Assert.Equal(api, document.RootElement.GetProperty("api").GetString());
        Assert.Equal(api == RuntimeLocalState.Api ? 2 : 1, document.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    private static void AssertCompletedReceipt(string runtimeRoot, string relativePath)
    {
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtimeRoot, relativePath)));
        Assert.Equal("sunder.runtime-local-reset-receipt", receipt.RootElement.GetProperty("format").GetString());
        Assert.Equal("completed", receipt.RootElement.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, receipt.RootElement.GetProperty("completedAtUtc").ValueKind);
        Assert.Contains(
            "package-data",
            receipt.RootElement.GetProperty("preservedPaths").EnumerateArray().Select(item => item.GetString()));
    }

    private static bool TryCreateHardLink(string existingPath, string newPath)
        => OperatingSystem.IsWindows()
            ? CreateHardLinkWindows(newPath, existingPath, 0)
            : CreateHardLinkUnix(existingPath, newPath) == 0;

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int CreateHardLinkUnix(string existingPath, string newPath);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWindows(
        string fileName,
        string existingFileName,
        nint securityAttributes);

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(
            ResolvePhysicalDirectory(Path.GetTempPath()),
            "SunderLocalStateTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string ResolvePhysicalDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            current = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
        }

        return current;
    }
}
