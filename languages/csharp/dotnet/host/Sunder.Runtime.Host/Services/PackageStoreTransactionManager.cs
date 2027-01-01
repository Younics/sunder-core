using System.Text.Json;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Infrastructure.Storage;

namespace Sunder.Runtime.Host.Services;

internal sealed class PackageStoreTransactionManager(
    RuntimePackagePaths paths,
    IPackageStoreFaultInjector? faultInjector)
{
    internal const int JournalSchemaVersion = 5;
    private readonly PackageStoreJournalFileSystem _fileSystem = new(paths, faultInjector);

    internal async Task PrepareAsync(
        PendingStoreStage stage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transactionDirectory = GetTransactionDirectory(stage.StageId);
        var journalPath = GetJournalPath(transactionDirectory);
        var journal = CreateJournal(stage, transactionDirectory);
        ValidateCommitPaths(journal, transactionDirectory, journalPath);
        DurableJsonDocument.CreateDirectory(transactionDirectory);
        PackageStorePathGuard.EnsureSafe(transactionDirectory, paths.TransactionRootPath);
        if (File.Exists(journalPath))
        {
            throw new InvalidDataException(
                $"Package store transaction '{stage.StageId}' already has durable evidence.");
        }

        await WriteJournalAsync(journalPath, journal).ConfigureAwait(false);
        Hit(PackageStoreFaultPoint.CutoverPrepared);
    }

    internal async Task AdvanceCutoverPhaseAsync(
        string transactionId,
        PackageStoreCutoverPhase phase)
    {
        var transactionDirectory = GetTransactionDirectory(transactionId);
        var journalPath = GetJournalPath(transactionDirectory);
        ValidateTransactionPaths(transactionDirectory, journalPath);
        var journal = await ReadJournalAsync(journalPath).ConfigureAwait(false);
        ValidateJournalIdentity(journal, transactionId, transactionDirectory);
        if (journal.CutoverPhase >= phase)
        {
            return;
        }
        if ((int)phase != (int)journal.CutoverPhase + 1)
        {
            throw new InvalidOperationException(
                $"Package store transaction '{transactionId}' cannot advance from cutover phase '{journal.CutoverPhase}' to '{phase}'.");
        }

        await WriteJournalAsync(journalPath, journal with { CutoverPhase = phase })
            .ConfigureAwait(false);
    }

    internal async Task MarkRuntimePublicationRequiredAsync(string transactionId)
    {
        var transactionDirectory = GetTransactionDirectory(transactionId);
        var journalPath = GetJournalPath(transactionDirectory);
        ValidateTransactionPaths(transactionDirectory, journalPath);
        var journal = await ReadJournalAsync(journalPath).ConfigureAwait(false);
        ValidateJournalIdentity(journal, transactionId, transactionDirectory);
        if (journal.CutoverPhase != PackageStoreCutoverPhase.PreCommitPolicyConfirmed
            || journal.Phase != PackageStoreTransactionPhase.Prepared)
        {
            throw new InvalidOperationException(
                $"Package store transaction '{transactionId}' cannot record Runtime publication at cutover phase '{journal.CutoverPhase}'.");
        }
        if (!journal.RequiresRuntimePublication)
        {
            await WriteJournalAsync(journalPath, journal with { RequiresRuntimePublication = true })
                .ConfigureAwait(false);
        }
    }

    internal async Task<PackageStoreCommitResult> CommitAsync(
        PendingStoreStage stage, InstalledPackageStore.UpdateLease update,
        CancellationToken cancellationToken, Action? durableCommitStarted)
    {
        var transactionDirectory = GetTransactionDirectory(stage.StageId);
        var journalPath = GetJournalPath(transactionDirectory);
        ValidateTransactionPaths(transactionDirectory, journalPath);
        var journal = await ReadJournalAsync(journalPath).ConfigureAwait(false);
        string? catalogCommitWarning = null;
        try
        {
            ValidateCommitPaths(journal, transactionDirectory, journalPath);
            ValidateCommitJournal(stage, journal, transactionDirectory);
        }
        catch (InvalidDataException exception)
        {
            PackageStoreStageManager.Cleanup(stage.PreparedArchives);
            return new PackageStoreCommitResult(
                PackageOperationResults.Failure(
                    $"Failed to commit package store transaction '{stage.StageId}': {exception.Message}"),
                PackageStoreCommitDisposition.RolledBack);
        }

        PackageStorePathGuard.EnsureSafe(transactionDirectory, paths.TransactionRootPath);

        try
        {
            Hit(PackageStoreFaultPoint.JournalPrepared);
            // Policy preparation and journal validation can outlast the request.
            // Once durable commit starts, finish or recover the whole transaction.
            cancellationToken.ThrowIfCancellationRequested();

            journal = journal with { CutoverPhase = PackageStoreCutoverPhase.DurableCommitStarted };
            await WriteJournalAsync(journalPath, journal);
            durableCommitStarted?.Invoke();
            Hit(PackageStoreFaultPoint.DurableCommitStarted);

            journal = journal with { Phase = PackageStoreTransactionPhase.PayloadsCommitting };
            await WriteJournalAsync(journalPath, journal);
            Hit(PackageStoreFaultPoint.PayloadsCommitting);
            journal = await _fileSystem.CommitPayloadsAsync(journal, journalPath);
            // The catalog switch makes these immutable blobs reachable. A crash
            // before that switch leaves only unreferenced files for recovery.
            foreach (var archive in stage.PreparedArchives)
                await LocalBrowserProjectionStore.PublishAsync(paths, archive);

            journal = journal with { Phase = PackageStoreTransactionPhase.PayloadsCommitted };
            await WriteJournalAsync(journalPath, journal);
            Hit(PackageStoreFaultPoint.PayloadsCommitted);

            journal = journal with { Phase = PackageStoreTransactionPhase.CatalogCommitting };
            await WriteJournalAsync(journalPath, journal);
            Hit(PackageStoreFaultPoint.CatalogReplacing);
            await update.WriteAsync(stage.DesiredPackages, CancellationToken.None);
            Hit(PackageStoreFaultPoint.CatalogReplaced);
            var committedJournal = journal with
            {
                CutoverPhase = PackageStoreCutoverPhase.DurableCommitted,
                Phase = PackageStoreTransactionPhase.CatalogCommitted,
            };
            Hit(PackageStoreFaultPoint.CatalogCommitRecording);
            await WriteJournalAsync(journalPath, committedJournal);
            journal = committedJournal;
            Hit(PackageStoreFaultPoint.CatalogCommitted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
            && journal.CutoverPhase < PackageStoreCutoverPhase.DurableCommitStarted)
        {
            PackageStoreStageManager.Cleanup(stage.PreparedArchives);
            await DiscardPreparedAsync(stage.StageId).ConfigureAwait(false);
            throw;
        }
        catch (PackageStoreSimulatedCrashException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (exception is DurableWriteIndeterminateException)
            {
                return Indeterminate(
                    stage,
                    $"A package transaction write became visible, but its durability could not be confirmed: {exception.Message}");
            }
            if (journal.Phase is PackageStoreTransactionPhase.CatalogCommitting
                    or PackageStoreTransactionPhase.CatalogCommitted
                || journal.CutoverPhase >= PackageStoreCutoverPhase.DurableCommitted)
            {
                var durableCommitRecorded = journal.Phase >= PackageStoreTransactionPhase.CatalogCommitted
                                            || journal.CutoverPhase >= PackageStoreCutoverPhase.DurableCommitted;
                IReadOnlyList<InstalledPackageRecord> authoritativeCatalog;
                try
                {
                    authoritativeCatalog = await update.ListAsync(CancellationToken.None);
                }
                catch (Exception readException)
                {
                    return Indeterminate(
                        stage,
                        $"The authoritative catalog could not be verified after an ambiguous durable write: {readException.Message}");
                }

                if (PackageStorePolicy.CatalogsEqual(authoritativeCatalog, journal.DesiredPackages))
                {
                    catalogCommitWarning =
                        $"The catalog write reported an error after the desired catalog became authoritative: {exception.Message}";
                    journal = journal with
                    {
                        CutoverPhase = PackageStoreCutoverPhase.DurableCommitted,
                        Phase = PackageStoreTransactionPhase.CatalogCommitted,
                    };
                    await WriteJournalAsync(journalPath, journal);
                }
                else if (!durableCommitRecorded
                         && PackageStorePolicy.CatalogsEqual(authoritativeCatalog, journal.PreviousPackages))
                {
                    return await RollBackOrReturnIndeterminateAsync(
                        update,
                        stage,
                        journal,
                        journalPath,
                        exception).ConfigureAwait(false);
                }
                else
                {
                    return Indeterminate(
                        stage,
                        "The authoritative catalog is indeterminate after an ambiguous durable write.");
                }
            }
            else
            {
                return await RollBackOrReturnIndeterminateAsync(
                    update,
                    stage,
                    journal,
                    journalPath,
                    exception).ConfigureAwait(false);
            }
        }

        try
        {
            Hit(PackageStoreFaultPoint.Cleanup);
            journal = await CleanupCommittedAsync(journal, journalPath);
            // A replacement or removal can release the last reference. The
            // writer still owns the catalog and rollback is no longer possible.
            if (journal.Actions.Count > 0 && stage.PreviousPackages.Count > 0)
                LocalBrowserProjectionStore.CollectGarbage(paths, stage.DesiredPackages, CancellationToken.None);
            journal = journal with { Phase = PackageStoreTransactionPhase.Completed };
            await WriteJournalAsync(journalPath, journal);
            var result = catalogCommitWarning is null
                ? stage.Result
                : stage.Result with
                {
                    Warnings = stage.Result.Warnings.Append(catalogCommitWarning).ToArray(),
                };
            return new PackageStoreCommitResult(result, PackageStoreCommitDisposition.Committed);
        }
        catch (Exception exception)
        {
            journal = journal with { Phase = PackageStoreTransactionPhase.CleanupPending };
            await WriteJournalAsync(journalPath, journal);
            var warnings = catalogCommitWarning is null
                ? stage.Result.Warnings
                : stage.Result.Warnings.Append(catalogCommitWarning).ToArray();
            return new PackageStoreCommitResult(
                stage.Result with
                {
                    Warnings = warnings.Concat([
                        $"Package files were committed, but garbage collection will retry after cleanup failed: {exception.Message}",
                    ]).ToArray(),
                },
                PackageStoreCommitDisposition.Committed);
        }
    }

    internal async Task<IReadOnlyList<string>> CompleteCutoverAsync(string transactionId)
    {
        var transactionDirectory = GetTransactionDirectory(transactionId);
        var journalPath = GetJournalPath(transactionDirectory);
        ValidateTransactionPaths(transactionDirectory, journalPath);
        if (!File.Exists(journalPath))
        {
            return [];
        }

        var journal = await ReadJournalAsync(journalPath).ConfigureAwait(false);
        ValidateJournalIdentity(journal, transactionId, transactionDirectory);
        if (journal.CutoverPhase == PackageStoreCutoverPhase.Completed)
        {
            PackageStoreFileSystem.TryDeleteDirectory(transactionDirectory);
            return [];
        }
        if (journal.CutoverPhase != PackageStoreCutoverPhase.OldGenerationStopped)
        {
            throw new InvalidOperationException(
                $"Package store transaction '{transactionId}' cannot complete from cutover phase '{journal.CutoverPhase}'.");
        }

        journal = journal with
        {
            CutoverPhase = PackageStoreCutoverPhase.Completed,
        };
        await WriteJournalAsync(journalPath, journal).ConfigureAwait(false);
        if (journal.Phase == PackageStoreTransactionPhase.Completed)
        {
            PackageStoreFileSystem.TryDeleteDirectory(transactionDirectory);
        }
        return [];
    }

    internal async Task DiscardPreparedAsync(string transactionId)
    {
        var transactionDirectory = GetTransactionDirectory(transactionId);
        var journalPath = GetJournalPath(transactionDirectory);
        ValidateTransactionPaths(transactionDirectory, journalPath);
        if (!File.Exists(journalPath))
        {
            PackageStoreFileSystem.TryDeleteDirectory(transactionDirectory);
            return;
        }

        var journal = await ReadJournalAsync(journalPath).ConfigureAwait(false);
        ValidateJournalIdentity(journal, transactionId, transactionDirectory);
        if (journal.CutoverPhase >= PackageStoreCutoverPhase.DurableCommitStarted)
        {
            throw new InvalidOperationException(
                $"Package store transaction '{transactionId}' cannot be discarded after durable commit started.");
        }
        PackageStoreFileSystem.TryDeleteDirectory(transactionDirectory);
    }

    private async Task<PackageStoreCommitResult> RollBackOrReturnIndeterminateAsync(
        InstalledPackageStore.UpdateLease update,
        PendingStoreStage stage,
        PackageStoreTransactionJournal journal,
        string journalPath,
        Exception commitException)
    {
        try
        {
            await RollBackAsync(update, journal, journalPath).ConfigureAwait(false);
            return new PackageStoreCommitResult(
                PackageOperationResults.Failure(
                    $"Failed to commit package store transaction '{stage.StageId}': {commitException.Message}"),
                PackageStoreCommitDisposition.RolledBack);
        }
        catch (Exception rollbackException)
        {
            return Indeterminate(
                stage,
                $"Rollback could not be verified after '{commitException.Message}': {rollbackException.Message}");
        }
    }

    private static PackageStoreCommitResult Indeterminate(
        PendingStoreStage stage,
        string detail)
    {
        var message =
            $"Failed to commit package store transaction '{stage.StageId}'; {detail} Transaction evidence was preserved for startup recovery.";
        return new PackageStoreCommitResult(
            PackageOperationResults.Failure(message),
            PackageStoreCommitDisposition.Indeterminate);
    }

    internal async Task RollBackAsync(InstalledPackageStore.UpdateLease update, PackageStoreTransactionJournal journal, string journalPath)
    {
        journal = await _fileSystem.RollBackAsync(journal, journalPath);
        await update.WriteAsync(journal.PreviousPackages, CancellationToken.None);
        journal = journal with { Phase = PackageStoreTransactionPhase.RolledBack };
        await WriteJournalAsync(journalPath, journal);
        PackageStoreFileSystem.TryDeleteDirectory(Path.GetDirectoryName(journalPath)!);
    }

    internal async Task<PackageStoreTransactionJournal> CleanupCommittedAsync(
        PackageStoreTransactionJournal journal,
        string journalPath) =>
        await _fileSystem.CleanupCommittedAsync(journal, journalPath);

    internal static Task WriteJournalAsync(string journalPath, PackageStoreTransactionJournal journal) =>
        DurableJsonDocument.WriteAsync(
            journalPath,
            journal,
            InstalledPackageStore.JsonOptions,
            CancellationToken.None);

    private static async Task<PackageStoreTransactionJournal> ReadJournalAsync(string journalPath)
    {
        try
        {
            return JsonSerializer.Deserialize<PackageStoreTransactionJournal>(
                       await File.ReadAllTextAsync(journalPath, CancellationToken.None).ConfigureAwait(false),
                       InstalledPackageStore.JsonOptions)
                   ?? throw new InvalidDataException(
                       $"Package transaction journal '{journalPath}' is invalid.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"Package transaction journal '{journalPath}' is invalid.",
                exception);
        }
    }

    private PackageStoreTransactionJournal CreateJournal(PendingStoreStage stage, string transactionDirectory)
    {
        var desiredById = stage.DesiredPackages.ToDictionary(package => package.PackageId, StringComparer.OrdinalIgnoreCase);
        var actions = new List<PackageStoreJournalAction>();
        var index = 0;
        foreach (var archive in stage.PreparedArchives)
        {
            actions.Add(new PackageStoreJournalAction(
                PackageStoreJournalActionKind.AddOrReplace,
                archive.StagingPath,
                archive.InstalledPath,
                Path.Combine(transactionDirectory, "backups", (index++).ToString("D4")),
                null));
        }

        var replacements = stage.PreparedArchives.Select(archive => archive.InstalledPath).ToHashSet(PathComparer);
        foreach (var previousPackage in stage.PreviousPackages)
        {
            if (desiredById.TryGetValue(previousPackage.PackageId, out var desiredPackage)
                && string.Equals(previousPackage.InstallPath, desiredPackage.InstallPath, PathComparison)
                || replacements.Contains(previousPackage.InstallPath))
            {
                continue;
            }

            actions.Add(new PackageStoreJournalAction(
                PackageStoreJournalActionKind.Remove,
                null,
                previousPackage.InstallPath,
                null,
                Path.Combine(paths.TombstoneRootPath, $"{stage.StageId}-{index++:D4}")));
        }

        return new PackageStoreTransactionJournal(
            JournalSchemaVersion,
            stage.StageId,
            PackageStoreCutoverPhase.Prepared,
            RequiresRuntimePublication: false,
            PackageStoreTransactionPhase.Prepared,
            stage.PreviousPackages,
            stage.DesiredPackages,
            actions);
    }

    private void ValidateCommitJournal(
        PendingStoreStage stage,
        PackageStoreTransactionJournal journal,
        string transactionDirectory)
    {
        ValidateJournalIdentity(journal, stage.StageId, transactionDirectory);
        var expected = CreateJournal(stage, transactionDirectory);
        if (journal.CutoverPhase != PackageStoreCutoverPhase.PreCommitPolicyConfirmed
            || journal.Phase != PackageStoreTransactionPhase.Prepared
            || !PackageStorePolicy.CatalogsEqual(journal.PreviousPackages, expected.PreviousPackages)
            || !PackageStorePolicy.CatalogsEqual(journal.DesiredPackages, expected.DesiredPackages)
            || !journal.Actions.SequenceEqual(expected.Actions))
        {
            throw new InvalidDataException(
                $"Package store transaction '{stage.StageId}' does not match its prepared durable evidence.");
        }
    }

    private void ValidateJournalIdentity(
        PackageStoreTransactionJournal journal,
        string transactionId,
        string transactionDirectory)
    {
        if (journal.SchemaVersion != JournalSchemaVersion
            || !string.Equals(journal.TransactionId, transactionId, StringComparison.Ordinal)
            || !Guid.TryParseExact(journal.TransactionId, "N", out _)
            || !Enum.IsDefined(journal.CutoverPhase)
            || !Enum.IsDefined(journal.Phase)
            || journal.PreviousPackages is null
            || journal.DesiredPackages is null
            || journal.Actions is null
            || !string.Equals(
                transactionDirectory,
                Path.Combine(paths.TransactionRootPath, transactionId),
                PathComparison))
        {
            throw new InvalidDataException(
                $"Package transaction journal in '{transactionDirectory}' is invalid.");
        }
    }

    private string GetTransactionDirectory(string transactionId) =>
        Path.Combine(paths.TransactionRootPath, transactionId);

    private static string GetJournalPath(string transactionDirectory) =>
        Path.Combine(transactionDirectory, "journal.json");

    private void ValidateTransactionPaths(string transactionDirectory, string journalPath)
    {
        PackageStorePathGuard.EnsureSafe(transactionDirectory, paths.TransactionRootPath);
        PackageStorePathGuard.EnsureSafe(journalPath, transactionDirectory);
    }

    private void ValidateCommitPaths(
        PackageStoreTransactionJournal journal,
        string transactionDirectory,
        string journalPath)
    {
        PackageStorePathGuard.EnsureSafe(transactionDirectory, paths.TransactionRootPath);
        PackageStorePathGuard.EnsureSafe(journalPath, transactionDirectory);
        foreach (var action in journal.Actions)
        {
            PackageStorePathGuard.EnsureSafe(action.TargetPath, paths.InstalledRootPath);
            if (action.StagingPath is not null)
            {
                PackageStorePathGuard.EnsureSafe(action.StagingPath, paths.StagingRootPath);
            }

            if (action.BackupPath is not null)
            {
                PackageStorePathGuard.EnsureSafe(action.BackupPath, transactionDirectory);
            }

            if (action.TombstonePath is not null)
            {
                PackageStorePathGuard.EnsureSafe(action.TombstonePath, paths.TombstoneRootPath);
            }
        }
    }

    private void Hit(PackageStoreFaultPoint point) => faultInjector?.Hit(point);

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
