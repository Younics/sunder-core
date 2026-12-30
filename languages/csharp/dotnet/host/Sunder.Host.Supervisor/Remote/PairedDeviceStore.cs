using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Companions;

namespace Sunder.Host.Supervisor;

internal sealed record PairedDevice(Guid Id, string Name, string Fingerprint, DateTimeOffset PairedAt,
    bool ManagePackages = false, bool Synced = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ManageStacks { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkerSettings { get; init; }
}

internal sealed record HubRegistration(Guid LinkId, string Name, string Account, byte[] Envelope, Guid[] Revoked)
{
    // Reserve space to revoke all already admitted devices even at the limit.
    internal const int MaxRevocations = 128;
}

// Guest enrollment is local. For synced devices keep rejected enrollment IDs
// for this link as well, so a later Hub lookup cannot undo local revocation.
internal sealed class PairedDeviceStore : IDisposable
{
    internal const int Capacity = 32;
    private readonly CompanionHost _host;
    private readonly CompanionStateFile _file;
    internal HubRegistration? Hub { get; private set; }

    internal PairedDeviceStore(string hostRoot, CompanionHost host)
    {
        host.Validate();
        _host = host;
        _file = new CompanionStateFile(hostRoot, "devices");
    }

    internal PairedDevice[] Load()
    {
        if (_file.Contents is not { } bytes) return [];
        try
        {
            if (OperatingSystem.IsWindows())
                bytes = ProtectedData.Unprotect(bytes, _host.Id.ToByteArray(), DataProtectionScope.CurrentUser);
            var list = JsonSerializer.Deserialize<DeviceList>(bytes, CompanionStateFile.Options) ?? throw Invalid();
            if (list.Version != (list.Hub is null ? 1 : 2) || list.HostId != _host.Id || list.HostKey != _host.Fingerprint) throw Invalid();
            Validate(list.Devices, list.Hub);
            Hub = list.Hub;
            return list.Devices;
        }
        catch (Exception error) when (error is JsonException or CryptographicException)
        {
            throw new InvalidDataException("Cannot read the paired device list.", error);
        }
    }

    internal void Save(PairedDevice[] devices, HubRegistration? hub = null)
    {
        Validate(devices, hub);
        Write(_file, _host, devices, hub);
        Hub = hub;
    }

    internal static void Reset(CompanionStateFile leasedDevices, CompanionHost replacement)
        => Write(leasedDevices, replacement, [], null);

    private static void Write(CompanionStateFile file, CompanionHost host, PairedDevice[] devices, HubRegistration? hub)
    {
        var list = new DeviceList(hub is null ? 1 : 2, host.Id, host.Fingerprint, devices, hub);
        var data = JsonSerializer.SerializeToUtf8Bytes(list, CompanionStateFile.Options);
        if (OperatingSystem.IsWindows())
            data = ProtectedData.Protect(data, host.Id.ToByteArray(), DataProtectionScope.CurrentUser);
        file.Commit(data);
    }

    private void Validate(PairedDevice[] devices, HubRegistration? hub)
    {
        if (devices is null || devices.Length > Capacity) throw Invalid();
        var ids = new HashSet<Guid> { Guid.Empty };
        if (hub is not null && (hub.LinkId == Guid.Empty || !CompanionHost.ValidName(hub.Name)
            || !CompanionHost.IsHex(hub.Account, 12)
            || hub.Envelope is not { Length: <= 1024 }
            || hub.Revoked is not { Length: <= HubRegistration.MaxRevocations + Capacity }
            || !hub.Revoked.All(ids.Add))) throw Invalid();
        var keys = new HashSet<string>(StringComparer.Ordinal) { _host.Fingerprint };
        foreach (var device in devices)
        {
            if (device is null || device.Synced && hub is null || !ids.Add(device.Id) || !CompanionPairing.ValidName(device.Name)
                || device.WorkerSettings is not null && !CompanionFieldGrants.Valid(device.WorkerSettings)
                || !CompanionHost.IsHex(device.Fingerprint, 64) || !keys.Add(device.Fingerprint)
                || device.PairedAt == default || device.PairedAt.Offset != TimeSpan.Zero) throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("Invalid paired device state for this Host.");
    public void Dispose() => _file.Dispose();
    private sealed record DeviceList(int Version, Guid HostId, string HostKey, PairedDevice[] Devices, HubRegistration? Hub = null);
}
