using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sunder.Package.Build.Tasks;

internal static class GeneratedOutputTransaction
{
    internal const string DevelopmentDirectory = "sunder-dev";
    internal const string DevelopmentMarker = ".sunder-generated-output";
    internal const string AggregateMarker = ".sunder-aggregate-generated-output";
    internal const string TransactionSuffix = ".sunder-output-transaction.json";
    private const string InstalledSuffix = ".installed";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public sealed record StagedOutput(string FinalPath, string StagedPath);

    public static void RecoverAndCleanup(params string[] finalPaths) => RecoverAndCleanup(finalPaths, null);

    // A caller can fail before Commit, during replacement, or during rollback.
    // Once a journal exists it owns every remaining stage until recovery retires it.
    internal static void DiscardStages(string? coordinator, string? stage, params string?[] files)
    {
        if (stage is null || coordinator is null) return;
        try
        {
            if (PathExists(TransactionPath(coordinator))) return;
            TryDeletePath(stage);
            foreach (var file in files)
                if (file is not null) File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Preserve the original failure. The next locked attempt also cleans orphans.
        }
    }

    internal static void RecoverAndCleanup(string[] finalPaths, Action<IReadOnlyList<TransactionEntry>>? verifyOwnership,
        Func<string, bool>? allowPreviousOutput = null)
    {
        var normalized = finalPaths.Select(NormalizePath).ToHashSet(PathComparer);
        if (verifyOwnership is null)
            foreach (var output in normalized.Where(path => Path.GetFileName(path) == DevelopmentDirectory).ToArray())
                normalized.Add(output + Sunder.Package.Format.SunderPackageFormat.DevelopmentImportsSuffix);
        foreach (var coordinatorPath in normalized)
        {
            var journalPath = TransactionPath(coordinatorPath);
            ValidateOptionalRegularFile(journalPath, "output transaction journal");
            var installedPath = journalPath + InstalledSuffix;
            ValidateOptionalRegularFile(installedPath, "output transaction completion marker");
            if (!File.Exists(journalPath)) continue;
            var transaction = ReadTransaction(journalPath, normalized, allowPreviousOutput);
            verifyOwnership?.Invoke(transaction.Outputs);
            if (IsInstalled(installedPath, transaction.Token))
            {
                Finalize(transaction, journalPath, installedPath);
            }
            else
            {
                Rollback(transaction, journalPath, installedPath);
            }
        }
        // An ownership check needs the original output/marker pairs recorded in
        // the journal. Never infer ownership from a backup's timestamp alone.
        CleanupOrphans(normalized, recoverLooseBackups: verifyOwnership is null);
    }

    public static void Commit(params StagedOutput[] outputs)
    {
        if (outputs.Length == 0) return;
        var token = Guid.NewGuid().ToString("D");
        var coordinatorPath = NormalizePath(outputs[0].FinalPath);
        var journalPath = TransactionPath(coordinatorPath);
        var installedPath = journalPath + InstalledSuffix;
        var entries = outputs.Select(output =>
        {
            var finalPath = NormalizePath(output.FinalPath);
            var stagedPath = NormalizePath(output.StagedPath);
            if (!PathExists(stagedPath)) throw new IOException($"Staged generated output '{stagedPath}' is missing.");
            if (IsMarkerSidecar(finalPath))
            {
                ValidateOptionalRegularFile(stagedPath, "staged generated output marker");
                ValidateOptionalRegularFile(finalPath, "generated output marker");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            return new TransactionEntry(
                finalPath,
                stagedPath,
                finalPath + ".backup-" + token,
                PathExists(finalPath));
        }).ToArray();
        var transaction = new Transaction(1, token, coordinatorPath, entries);
        var journalStagingPath = journalPath + ".write-" + Guid.NewGuid().ToString("N");
        var journalCreated = false;
        try
        {
            WriteDurableJson(journalStagingPath, transaction);
            File.Move(journalStagingPath, journalPath);
            journalCreated = true;
            foreach (var entry in entries)
            {
                if (entry.Existed) Move(entry.FinalPath, entry.BackupPath);
            }
            foreach (var entry in entries) Move(entry.StagedPath, entry.FinalPath);
            WriteDurableText(installedPath, token + Environment.NewLine);
            Finalize(transaction, journalPath, installedPath);
        }
        catch (Exception exception)
        {
            TryDeletePath(journalStagingPath);
            if (!journalCreated || !File.Exists(journalPath) || IsInstalled(installedPath, token)) throw;
            try
            {
                Rollback(transaction, journalPath, installedPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Generated output replacement failed and could not be fully rolled back.",
                    exception,
                    rollbackException);
            }
            throw;
        }
    }

    private static bool IsInstalled(string path, string token)
    {
        if (!File.Exists(path)) return false;
        ValidateOptionalRegularFile(path, "output transaction completion marker");
        if (new FileInfo(path).Length > 128) throw new InvalidDataException("Invalid output transaction completion marker.");
        return File.ReadAllText(path).Trim() == token;
    }

    private static Transaction ReadTransaction(string journalPath, IReadOnlySet<string> allowedPaths,
        Func<string, bool>? allowPreviousOutput)
    {
        Transaction transaction;
        try
        {
            if (new FileInfo(journalPath).Length > 1024 * 1024)
                throw new InvalidDataException("Transaction journal exceeds 1 MiB.");
            transaction = JsonSerializer.Deserialize<Transaction>(File.ReadAllBytes(journalPath), JsonOptions)
                          ?? throw new InvalidDataException("Transaction journal was empty.");
            if (transaction.Outputs is not { Length: > 0 } || transaction.Outputs.Length > allowedPaths.Count
                || transaction.Outputs.Any(entry => entry is null || !Absolute(entry.FinalPath)
                    || !Absolute(entry.StagedPath) || !Absolute(entry.BackupPath))
                || !Absolute(transaction.CoordinatorPath))
                throw new InvalidDataException("Invalid transaction outputs.");
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
        {
            throw new InvalidDataException(
                $"Generated output transaction journal '{journalPath}' is unreadable; refusing unsafe recovery.",
                exception);
        }
        transaction = transaction with
        {
            CoordinatorPath = NormalizePath(transaction.CoordinatorPath),
            Outputs = transaction.Outputs.Select(static output => new TransactionEntry(
                NormalizePath(output.FinalPath),
                NormalizePath(output.StagedPath),
                NormalizePath(output.BackupPath),
                output.Existed)).ToArray(),
        };
        if (transaction.SchemaVersion != 1
            || !Guid.TryParseExact(transaction.Token, "D", out _)
            || !PathsEqual(TransactionPath(transaction.CoordinatorPath), journalPath)
            || !PathsEqual(transaction.Outputs[0].FinalPath, transaction.CoordinatorPath)
            || transaction.Outputs.Select(entry => entry.FinalPath).Distinct(PathComparer).Count() != transaction.Outputs.Length)
        {
            throw new InvalidDataException($"Generated output transaction journal '{journalPath}' is invalid; refusing unsafe recovery.");
        }
        foreach (var output in transaction.Outputs)
        {
            var finalPath = Path.GetFullPath(output.FinalPath);
            var validStage = IsTemporary(output.StagedPath, finalPath + ".stage-");
            if (!validStage && finalPath.EndsWith(DevelopmentMarker, PathComparison))
            {
                var outputRoot = finalPath[..^DevelopmentMarker.Length];
                validStage = output.StagedPath.EndsWith(DevelopmentMarker, PathComparison)
                             && IsTemporary(output.StagedPath[..^DevelopmentMarker.Length], outputRoot + ".stage-");
            }
            if ((!allowedPaths.Contains(finalPath) && allowPreviousOutput?.Invoke(finalPath) != true)
                || !validStage
                || !PathsEqual(output.BackupPath, finalPath + ".backup-" + transaction.Token))
            {
                throw new InvalidDataException(
                    $"Generated output transaction journal '{journalPath}' contains unsafe paths; refusing recovery.");
            }
            if (IsMarkerSidecar(finalPath))
            {
                ValidateOptionalRegularFile(finalPath, "generated output marker");
                ValidateOptionalRegularFile(output.StagedPath, "staged generated output marker");
                ValidateOptionalRegularFile(output.BackupPath, "backed-up generated output marker");
            }
        }
        return transaction;

        static bool Absolute(string? path) => !string.IsNullOrEmpty(path) &&
            Path.IsPathFullyQualified(path) && PathsEqual(path, Path.GetFullPath(path));
    }

    private static void Rollback(Transaction transaction, string journalPath, string installedPath)
    {
        // Restore the data before its marker. Leave uninstalled stages in
        // place until the journal is gone so a second recovery can still
        // distinguish a failed rename from an installed output.
        foreach (var output in transaction.Outputs)
        {
            if (output.Existed && PathExists(output.BackupPath))
            {
                if (PathExists(output.FinalPath) && PathExists(output.StagedPath))
                    throw new IOException($"Output '{output.FinalPath}' appeared during replacement; preserving both versions.");
                if (PathExists(output.FinalPath)) Move(output.FinalPath, output.StagedPath);
                Move(output.BackupPath, output.FinalPath);
            }
            else if (!output.Existed && !PathExists(output.StagedPath) && PathExists(output.FinalPath))
            {
                // A failed move can leave the staged item and a new, unrelated
                // destination in place. Only undo moves that actually happened.
                Move(output.FinalPath, output.StagedPath);
            }
        }
        File.Delete(journalPath);
        TryDeletePath(installedPath);
        foreach (var output in transaction.Outputs) DeleteTransactionPath(output, output.StagedPath);
    }

    private static void Finalize(Transaction transaction, string journalPath, string installedPath)
    {
        foreach (var output in transaction.Outputs)
        {
            if (!PathExists(output.FinalPath))
            {
                throw new IOException($"Committed generated output '{output.FinalPath}' is missing during crash recovery.");
            }
            if (IsMarkerSidecar(output.FinalPath))
            {
                ValidateOptionalRegularFile(output.FinalPath, "committed generated output marker");
            }
        }
        foreach (var output in transaction.Outputs)
        {
            DeleteTransactionPath(output, output.BackupPath);
            DeleteTransactionPath(output, output.StagedPath);
        }
        File.Delete(journalPath);
        TryDeletePath(installedPath);
    }

    // User files may share a prefix with an output. Only a sibling with the
    // exact generated suffix belongs to this transaction.
    private static bool IsTemporary(string path, string prefix, bool backup = false)
    {
        if (!path.StartsWith(prefix, PathComparison)) return false;
        var token = path.AsSpan(prefix.Length);
        // Node stages include hyphens. .NET stages omit them.
        return token.Length == 36 && Guid.TryParseExact(token, "D", out _)
               || !backup && token.Length == 32 && Guid.TryParseExact(token, "N", out _);
    }

    private static void CleanupOrphans(IEnumerable<string> finalPaths, bool recoverLooseBackups)
    {
        foreach (var finalPath in finalPaths)
        {
            var markerSidecar = IsMarkerSidecar(finalPath);
            if (markerSidecar) ValidateOptionalRegularFile(finalPath, "generated output marker");
            var parent = Path.GetDirectoryName(finalPath);
            if (parent is null || !Directory.Exists(parent)) continue;
            var name = Path.GetFileName(finalPath);
            foreach (var stage in Directory.EnumerateFileSystemEntries(parent, name + ".stage-*"))
            {
                var candidate = stage.EndsWith(DevelopmentMarker, PathComparison) ? stage[..^DevelopmentMarker.Length] : stage;
                if (!IsTemporary(candidate, finalPath + ".stage-")) continue;
                if (markerSidecar || IsMarkerSidecar(stage))
                {
                    ValidateOptionalRegularFile(stage, "orphaned staged generated output marker");
                    File.Delete(stage);
                }
                else
                {
                    DeletePath(stage);
                }
            }
            foreach (var write in Directory.EnumerateFileSystemEntries(parent, name + TransactionSuffix + ".write-*"))
            {
                if (!IsTemporary(write, finalPath + TransactionSuffix + ".write-")) continue;
                ValidateOptionalRegularFile(write, "staged output transaction journal");
                File.Delete(write);
            }
            File.Delete(finalPath + TransactionSuffix + InstalledSuffix);
            if (!recoverLooseBackups) continue;
            var backups = Directory.EnumerateFileSystemEntries(parent, name + ".backup-*")
                .Where(path => IsTemporary(path, finalPath + ".backup-", backup: true))
                .Select(path =>
                {
                    if (markerSidecar) ValidateOptionalRegularFile(path, "orphaned backed-up generated output marker");
                    return new { Path = path, LastWrite = File.GetLastWriteTimeUtc(path) };
                })
                .OrderByDescending(static item => item.LastWrite)
                .ThenBy(static item => item.Path, PathComparer)
                .ToArray();
            if (backups.Length == 0) continue;
            if (!PathExists(finalPath)) Move(backups[0].Path, finalPath);
            foreach (var backup in backups)
            {
                if (markerSidecar) File.Delete(backup.Path);
                else DeletePath(backup.Path);
            }
        }
    }

    private static bool IsMarkerSidecar(string path)
        => path.EndsWith(DevelopmentMarker, PathComparison)
           || path.EndsWith(AggregateMarker, PathComparison)
           || path.EndsWith(Sunder.Package.Format.SunderPackageFormat.DevelopmentImportsSuffix, PathComparison);

    private static void ValidateOptionalRegularFile(string path, string label)
    {
        if (!PathExists(path)) return;
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) != 0 || (attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"The {label} '{path}' must be a regular file.");
        }
    }

    private static void DeleteTransactionPath(TransactionEntry output, string path)
    {
        if (IsMarkerSidecar(output.FinalPath))
        {
            ValidateOptionalRegularFile(path, "generated output marker transaction artifact");
            File.Delete(path);
        }
        else
        {
            DeletePath(path);
        }
    }

    private static void WriteDurableJson(string path, Transaction transaction)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
        JsonSerializer.Serialize(stream, transaction, JsonOptions);
        stream.WriteByte((byte)'\n');
        stream.Flush(flushToDisk: true);
    }

    private static void WriteDurableText(string path, string value)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
        using var writer = new StreamWriter(stream, leaveOpen: true);
        writer.Write(value);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    private static void Move(string source, string destination)
    {
        if (Directory.Exists(source) && !IsReparsePoint(source)) Directory.Move(source, destination);
        else File.Move(source, destination);
    }

    private static void DeletePath(string path)
    {
        if (!PathExists(path)) return;
        if (Directory.Exists(path) && !IsReparsePoint(path)) Directory.Delete(path, recursive: true);
        else File.Delete(path);
    }

    private static void TryDeletePath(string path)
    {
        try
        {
            DeletePath(path);
        }
        catch
        {
            // Best-effort cleanup leaves the journal or lock to drive later recovery.
        }
    }

    private static bool PathExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static string TransactionPath(string coordinatorPath)
        => NormalizePath(coordinatorPath) + TransactionSuffix;

    private static string NormalizePath(string path)
        => GeneratedOutputPathSafety.NormalizeTrustedSystemAliases(path);

    private static bool PathsEqual(string left, string right)
        => string.Equals(left, right, PathComparison);

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record Transaction(int SchemaVersion, string Token, string CoordinatorPath, TransactionEntry[] Outputs);

    internal sealed record TransactionEntry(string FinalPath, string StagedPath, string BackupPath, bool Existed);
}
