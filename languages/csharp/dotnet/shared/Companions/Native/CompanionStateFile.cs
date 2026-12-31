using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Runtime.LocalState;

namespace Sunder.Companions;

// A single writer holds the lease across load, validation and replacement.
// Runtime package storage is never a parent of this directory.
internal sealed class CompanionStateFile : IDisposable
{
    private readonly int _maximumBytes;
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5,
    };
    private readonly string _directory;
    private readonly string _identity;
    private readonly string _path;
    private readonly FileStream _lease;
    private readonly string _leasePath;
    private readonly string _leaseIdentity;
    internal byte[]? Contents { get; private set; }

    internal CompanionStateFile(string root, string name)
    {
        if (name is not ("devices" or "identity" or "profiles" or "desktop" or "layout")) throw new ArgumentOutOfRangeException(nameof(name));
        // A full set of profiles includes 32 independently protected Windows
        // envelopes in addition to the escaped display names and public pins.
        // Each of 32 devices can also have 32 reviewed field identities.
        _maximumBytes = name switch
        {
            "profiles" => 64 * 1024,
            "devices" => 128 * 1024,
            "layout" => 65 * 1024, // 64 KiB of preferences plus the Host and revision.
            _ => 32 * 1024,
        };
        _directory = Path.Combine(Path.GetFullPath(root), "companions");
        _path = Path.Combine(_directory, name + ".v1");
        EnsurePrivateDirectory(root, _directory);
        _identity = RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(_directory);
        ValidateDirectory();
        _leasePath = Path.Combine(_directory, name + ".lock");
        ValidateExisting(_leasePath);
        _lease = Create(_leasePath, FileMode.OpenOrCreate);
        try
        {
            _leaseIdentity = RuntimeOwnedFileSystem.GetMutableRegularFileIdentity(_directory, _leasePath);
            ValidateDirectory();
            Contents = ReadCommitted();
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    private byte[]? ReadCommitted()
    {
        if (!ValidateExisting(_path)) return null;
        using var stream = File.OpenRead(_path);
        if (stream.Length <= 0 || stream.Length > _maximumBytes) throw Invalid();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal T? Read<T>() where T : class
    {
        if (Contents is null) return null;
        try { return JsonSerializer.Deserialize<T>(Contents, Options) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    internal void Commit(byte[] data)
    {
        if (data.Length <= 0 || data.Length > _maximumBytes) throw Invalid();
        VerifyCurrent();
        var temp = Path.Combine(_directory, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var output = Create(temp, FileMode.CreateNew))
            {
                created = true;
                output.Write(data);
                output.Flush(flushToDisk: true);
            }
            VerifyCurrent();
            if (!ValidateExisting(temp)) throw Invalid();
            File.Move(temp, _path, overwrite: Contents is not null);
            created = false;
            Contents = data;
            if (!OperatingSystem.IsWindows() && !RuntimeOwnedFileSystem.TrySyncDirectory(_directory))
                throw new IOException("Could not synchronize companion state.");
            VerifyCurrent();
        }
        finally
        {
            if (created)
            {
                ValidateDirectory();
                File.Delete(temp);
            }
        }
    }

    internal void VerifyCurrent()
    {
        ObjectDisposedException.ThrowIf(_lease.SafeFileHandle.IsClosed, this);
        ValidateDirectory();
        RuntimeOwnedFileSystem.ValidateMutableRegularFileIdentity(_directory, _leasePath, _leaseIdentity);
        if (!ReadCommitted().AsSpan().SequenceEqual(Contents)) throw Invalid();
    }

    private void ValidateDirectory()
    {
        RuntimeOwnedFileSystem.ValidateMutableDirectoryIdentity(_directory, _identity);
        ValidatePrivacy(_directory);
    }

    internal static void EnsurePrivateDirectory(string root, string path)
    {
        RuntimeOwnedFileSystem.ValidateNoReparsePointAncestors(path);
        if (OperatingSystem.IsWindows()) CreatePrivateDirectory(path);
        else Directory.CreateDirectory(path, OwnerOnly | UnixFileMode.UserExecute);
        RuntimeOwnedFileSystem.ValidateMutableDirectory(root, path);
        ValidatePrivacy(path);
    }

    private static void ValidatePrivacy(string path)
    {
        if (OperatingSystem.IsWindows()) ValidateAccess(new DirectoryInfo(path).GetAccessControl());
        else if (File.GetUnixFileMode(path) != (OwnerOnly | UnixFileMode.UserExecute)) throw Invalid();
    }

    private bool ValidateExisting(string path)
    {
        RuntimeOwnedFileSystem.ValidateNoReparsePointAncestors(path);
        if (!Path.Exists(path)) return false;
        RuntimeOwnedFileSystem.ValidateMutableRegularFile(_directory, path);
        if (OperatingSystem.IsWindows()) ValidateAccess(new FileInfo(path).GetAccessControl());
        else if (File.GetUnixFileMode(path) != OwnerOnly) throw Invalid();
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static void CreatePrivateDirectory(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw Invalid();
        var acl = new DirectorySecurity();
        acl.SetOwner(user);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(acl);
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateAccess(FileSystemSecurity acl)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw Invalid();
        var granted = false;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            if (!user.Equals(rule.IdentityReference)) throw Invalid();
            granted = true;
        }
        if (!granted) throw Invalid();
    }

    private static FileStream Create(string path, FileMode mode)
        => OperatingSystem.IsWindows()
            ? RuntimeOwnedFileSystem.CreateFile(path, mode, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough)
            : new FileStream(path, new FileStreamOptions
            {
                Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None,
                Options = FileOptions.WriteThrough, UnixCreateMode = OwnerOnly,
            });

    private static InvalidDataException Invalid() => new("Invalid or changed companion state.");
    public void Dispose() => _lease.Dispose();
}
