using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Companions;
using Sunder.Runtime.LocalState;

namespace Sunder.Host.Supervisor;

internal sealed record PairedDevice(Guid Id, string Name, string Fingerprint, DateTimeOffset PairedAt);

// Only the active allowlist is durable. Removing a device retires its random
// enrollment ID; pairing the same key again cannot restore an old session.
internal sealed class PairedDeviceStore : IDisposable
{
    internal const int Capacity = 32;
    private const int MaximumBytes = 32 * 1024;
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5,
    };
    private readonly CompanionHost _host;
    private readonly string _directory;
    private readonly string _identity;
    private readonly string _path;
    private readonly FileStream _lease;
    private byte[]? _committed;

    internal PairedDeviceStore(string hostRoot, CompanionHost host)
    {
        host.Validate();
        _host = host;
        _directory = Path.Combine(Path.GetFullPath(hostRoot), "companions");
        _path = Path.Combine(_directory, "devices.v1");
        RuntimeOwnedFileSystem.ValidateNoReparsePointAncestors(_directory);
        if (OperatingSystem.IsWindows()) CreatePrivateDirectory(_directory);
        else Directory.CreateDirectory(_directory, OwnerOnly | UnixFileMode.UserExecute);
        RuntimeOwnedFileSystem.ValidateMutableDirectory(hostRoot, _directory);
        _identity = RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(_directory);
        ValidateDirectory();
        var path = Path.Combine(_directory, "devices.lock");
        ValidateExisting(path);
        _lease = Create(path, FileMode.OpenOrCreate);
    }

    internal PairedDevice[] Load()
    {
        ValidateDirectory();
        _committed = ReadCommitted();
        if (_committed is null) return [];
        try
        {
            var bytes = _committed;
            if (OperatingSystem.IsWindows())
                bytes = ProtectedData.Unprotect(bytes, _host.Id.ToByteArray(), DataProtectionScope.CurrentUser);
            var document = JsonSerializer.Deserialize<DeviceList>(bytes, Options) ?? throw Invalid();
            if (document.Version != 1 || document.HostId != _host.Id || document.HostKey != _host.Fingerprint)
                throw Invalid();
            Validate(document.Devices);
            return document.Devices;
        }
        catch (Exception error) when (error is JsonException or CryptographicException)
        {
            throw new InvalidDataException("Cannot read the paired device list.", error);
        }
    }

    private byte[]? ReadCommitted()
    {
        if (!ValidateExisting(_path)) return null;
        using var stream = File.OpenRead(_path);
        if (stream.Length is <= 0 or > MaximumBytes) throw Invalid();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal void Save(PairedDevice[] devices)
    {
        Validate(devices);
        ValidateDirectory();
        if (!ReadCommitted().AsSpan().SequenceEqual(_committed)) throw Invalid();
        var data = JsonSerializer.SerializeToUtf8Bytes(new DeviceList(1, _host.Id, _host.Fingerprint, devices), Options);
        if (OperatingSystem.IsWindows())
            data = ProtectedData.Protect(data, _host.Id.ToByteArray(), DataProtectionScope.CurrentUser);
        if (data.Length > MaximumBytes) throw Invalid();
        var temp = Path.Combine(_directory, $".devices.{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var output = Create(temp, FileMode.CreateNew))
            {
                created = true;
                output.Write(data);
                output.Flush(flushToDisk: true);
            }
            ValidateDirectory();
            if (!ValidateExisting(temp)) throw Invalid();
            File.Move(temp, _path, overwrite: true);
            created = false;
            if (!OperatingSystem.IsWindows() && !HostDirectory.TrySync(_directory))
                throw new IOException("Could not synchronize the paired device list.");
            _committed = data;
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

    private void ValidateDirectory()
    {
        RuntimeOwnedFileSystem.ValidateMutableDirectoryIdentity(_directory, _identity);
        if (OperatingSystem.IsWindows()) ValidateAccess(new DirectoryInfo(_directory).GetAccessControl());
        else if (File.GetUnixFileMode(_directory) != (OwnerOnly | UnixFileMode.UserExecute)) throw Invalid();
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

    private void Validate(PairedDevice[] devices)
    {
        if (devices is null || devices.Length > Capacity) throw Invalid();
        var ids = new HashSet<Guid> { Guid.Empty };
        var keys = new HashSet<string>(StringComparer.Ordinal) { _host.Fingerprint };
        foreach (var device in devices)
        {
            if (device is null || !ids.Add(device.Id) || !CompanionPairing.ValidName(device.Name)
                || !CompanionHost.IsHex(device.Fingerprint, 64) || !keys.Add(device.Fingerprint)
                || device.PairedAt == default || device.PairedAt.Offset != TimeSpan.Zero) throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("Invalid paired device state for this Host.");
    public void Dispose() => _lease.Dispose();
    private sealed record DeviceList(int Version, Guid HostId, string HostKey, PairedDevice[] Devices);
}
