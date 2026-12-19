using Sunder.Sdk.Compatibility;

namespace Sunder.Sdk.Abstractions;

/// <summary>System controls recognised by Sunder. Availability depends on the OS and process.</summary>
[SunderSdkCapability(SunderSdkCapabilities.SystemPermissionsV1)]
public enum SystemPermission
{
    /// <summary>Modify other installed applications.</summary>
    AppManagement = 1,
    /// <summary>Control other applications through accessibility APIs.</summary>
    Accessibility,
    /// <summary>Capture the contents of the screen.</summary>
    ScreenRecording,
    /// <summary>Observe input outside the application.</summary>
    InputMonitoring,
    /// <summary>Use a camera.</summary>
    Camera,
    /// <summary>Use a microphone.</summary>
    Microphone,
}

/// <summary>The process whose authorization matters for this operation.</summary>
[SunderSdkCapability(SunderSdkCapabilities.SystemPermissionsV1)]
public enum SystemPermissionOwner
{
    /// <summary>The local Sunder Supervisor. Its permissions do not prove a child process's access.</summary>
    Supervisor = 1,
    /// <summary>The Sunder desktop application.</summary>
    Desktop,
}

/// <summary>One OS control and the process that needs it.</summary>
[SunderSdkCapability(SunderSdkCapabilities.SystemPermissionsV1)]
public sealed record SystemPermissionTarget(SystemPermission Permission, SystemPermissionOwner Owner = SystemPermissionOwner.Supervisor);

/// <summary>A point-in-time observation. Always handle failure of the actual operation.</summary>
[SunderSdkCapability(SunderSdkCapabilities.SystemPermissionsV1)]
public enum SystemPermissionStatus
{
    /// <summary>There is no conclusive silent check for this control.</summary>
    Unknown,
    /// <summary>The OS confirmed access for this process.</summary>
    Granted,
    /// <summary>The OS reports that the process currently lacks access.</summary>
    Denied,
    /// <summary>The owner, platform integration or session is unavailable.</summary>
    Unavailable,
    /// <summary>This platform has no equivalent persistent permission.</summary>
    NotApplicable,
}

/// <summary>A check for one target. SetupAcknowledged records guide completion only; it never establishes access.</summary>
[SunderSdkCapability(SunderSdkCapabilities.SystemPermissionsV1)]
public sealed record SystemPermissionResult(SystemPermissionTarget Target, SystemPermissionStatus Status,
    bool SetupAcknowledged, bool CanOpenSettings);

/// <summary>App service for system permission checks and user-initiated setup. Never grants rights or replays operations.</summary>
[SunderSdkCapability(SunderSdkCapabilities.SystemPermissionsV1)]
public interface IPackageSystemPermissions
{
    /// <summary>Checks one target without opening a window, changing preferences or prompting the user.</summary>
    ValueTask<SystemPermissionResult> CheckAsync(SystemPermissionTarget target, CancellationToken cancellationToken = default);

    /// <summary>Checks up to twelve distinct targets in order. From a user action, offers one guide for outstanding
    /// controls and checks again on return. Set afterAccessDenied only following a real access failure to revisit
    /// uncheckable setup. Dismissing the guide does not imply consent.</summary>
    ValueTask<IReadOnlyList<SystemPermissionResult>> RequestAsync(IReadOnlyList<SystemPermissionTarget> targets,
        bool afterAccessDenied = false, CancellationToken cancellationToken = default);

    /// <summary>From a user action, opens the system page for one target. True reports launch only.</summary>
    ValueTask<bool> OpenSettingsAsync(SystemPermissionTarget target, CancellationToken cancellationToken = default);
}
