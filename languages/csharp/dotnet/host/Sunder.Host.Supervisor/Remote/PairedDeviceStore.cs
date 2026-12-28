using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Companions;

namespace Sunder.Host.Supervisor;

internal sealed record PairedDevice(Guid Id, string Name, string Fingerprint, DateTimeOffset PairedAt,
    bool ManagePackages = false);

// Only the active allowlist is durable. Removing a device retires its random
// enrollment ID; pairing the same key again cannot restore an old session.
internal sealed class PairedDeviceStore : IDisposable
{
    internal const int Capacity = 32;
    private readonly CompanionHost _host;
    private readonly CompanionStateFile _file;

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
            if (list.Version != 1 || list.HostId != _host.Id || list.HostKey != _host.Fingerprint) throw Invalid();
            Validate(list.Devices);
            return list.Devices;
        }
        catch (Exception error) when (error is JsonException or CryptographicException)
        {
            throw new InvalidDataException("Cannot read the paired device list.", error);
        }
    }

    internal void Save(PairedDevice[] devices)
    {
        Validate(devices);
        Write(_file, _host, devices);
    }

    internal static void Reset(CompanionStateFile leasedDevices, CompanionHost replacement)
        => Write(leasedDevices, replacement, []);

    private static void Write(CompanionStateFile file, CompanionHost host, PairedDevice[] devices)
    {
        var list = new DeviceList(1, host.Id, host.Fingerprint, devices);
        var data = JsonSerializer.SerializeToUtf8Bytes(list, CompanionStateFile.Options);
        if (OperatingSystem.IsWindows())
            data = ProtectedData.Protect(data, host.Id.ToByteArray(), DataProtectionScope.CurrentUser);
        file.Commit(data);
    }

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
    public void Dispose() => _file.Dispose();
    private sealed record DeviceList(int Version, Guid HostId, string HostKey, PairedDevice[] Devices);
}
