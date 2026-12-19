using System.Diagnostics;
using Sunder.Sdk.Abstractions;
using static Sunder.Sdk.Abstractions.SystemPermission;
using static Sunder.Sdk.Abstractions.SystemPermissionStatus;

namespace Sunder.App.Services;

internal enum PermissionDesktop { Mac, Windows, Gnome, Linux, Unsupported }

internal sealed record PermissionPage(string Title, string Instruction, Uri? Uri, bool UseSupervisorTile = false);

// The only source of Settings destinations, guidance and permission observations.
// A package can select a control, never a URL, executable, path, prompt or PID.
internal sealed class SystemPermissionPlatform(
    PermissionDesktop desktop, string stateRoot, Func<MacOsAppManagementGuide?> supervisor,
    Func<Uri, Task<bool>> launchUri, Func<string, CancellationToken, Task<bool?>>? checkSupervisor = null)
{
    private const string GnomeSettings = "/usr/bin/gnome-control-center";
    private const string MacPrivacy = "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_";
    internal static readonly SystemPermissionTarget AppManagementTarget = new(AppManagement);

    internal static PermissionDesktop CurrentDesktop =>
        OperatingSystem.IsMacOS() ? PermissionDesktop.Mac :
        OperatingSystem.IsWindows() ? PermissionDesktop.Windows :
        !OperatingSystem.IsLinux() ? PermissionDesktop.Unsupported :
        File.Exists(GnomeSettings) && Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?
            .Split(':').Contains("GNOME", StringComparer.OrdinalIgnoreCase) == true
            ? PermissionDesktop.Gnome : PermissionDesktop.Linux;

    internal MacOsAppManagementGuide? Supervisor => supervisor();

    internal PermissionPage? Page(SystemPermissionTarget target)
    {
        var managed = target.Owner == SystemPermissionOwner.Supervisor;
        var owner = managed ? "Sunder Supervisor" : "Sunder";
        return (desktop, target.Permission) switch
        {
            (PermissionDesktop.Mac, AppManagement) when managed =>
                new("App Management", "Let Sunder Supervisor and its packages change other apps.",
                    new(MacPrivacy + "AppBundles"), true),
            (PermissionDesktop.Mac, Accessibility) =>
                new("Accessibility", $"Let {owner} control other apps.", new(MacPrivacy + "Accessibility"), managed),
            (PermissionDesktop.Mac, ScreenRecording) =>
                new("Screen Recording", $"Let {owner} capture your screen.", new(MacPrivacy + "ScreenCapture"), managed),
            (PermissionDesktop.Mac, InputMonitoring) =>
                new("Input Monitoring", $"Let {owner} monitor keyboard and mouse input.", new(MacPrivacy + "ListenEvent"), managed),
            (PermissionDesktop.Windows, Camera) =>
                new("Camera", "Allow desktop apps to use the camera.", new("ms-settings:privacy-webcam")),
            (PermissionDesktop.Windows, Microphone) =>
                new("Microphone", "Allow desktop apps to use the microphone.", new("ms-settings:privacy-microphone")),
            (PermissionDesktop.Windows, ScreenRecording) =>
                new("Screen capture", "Review access to screenshots and screen recording.", new("ms-settings:privacy-graphicscaptureprogrammatic")),
            (PermissionDesktop.Gnome, Camera) =>
                new("Camera", "Check camera access under Privacy & Security → Cameras.", null),
            _ => null,
        };
    }

    internal static void Validate(SystemPermissionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Enum.IsDefined(target.Permission) || !Enum.IsDefined(target.Owner))
            throw new ArgumentOutOfRangeException(nameof(target));
    }

    internal async Task<SystemPermissionResult> CheckAsync(SystemPermissionTarget target, CancellationToken token)
    {
        Validate(target);
        token.ThrowIfCancellationRequested();
        SystemPermissionStatus status;
        try
        {
            status = await ObserveAsync(target, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex) && !token.IsCancellationRequested)
        {
            AppSessionLog.WriteError($"Unable to check {target.Owner} {target.Permission}.", ex);
            status = Unavailable;
        }
        token.ThrowIfCancellationRequested();
        var canOpen = status is not (Unavailable or NotApplicable) && Page(target) is not null;
        return new(target, status, canOpen && status == Unknown && File.Exists(Marker(target)), canOpen);
    }

    private async Task<SystemPermissionStatus> ObserveAsync(SystemPermissionTarget target, CancellationToken token)
    {
        var permission = target.Permission;
        if (desktop == PermissionDesktop.Mac || desktop == PermissionDesktop.Windows && permission is Camera or Microphone)
        {
            // The signed products don't declare capture-device entitlements.
            if (desktop == PermissionDesktop.Mac && permission is Camera or Microphone) return Unavailable;
            if (permission == AppManagement && (target.Owner != SystemPermissionOwner.Supervisor
                || OperatingSystem.IsMacOS() && !OperatingSystem.IsMacOSVersionAtLeast(13))) return NotApplicable;
            var name = permission.ToString();
            bool? allowed;
            if (target.Owner == SystemPermissionOwner.Supervisor)
            {
                if (checkSupervisor is null || desktop == PermissionDesktop.Mac && Supervisor is null) return Unavailable;
                allowed = await checkSupervisor(name, token).ConfigureAwait(false);
            }
            else
            {
                allowed = await Task.Run(() => SystemPermissionChecks.Check(name), token).ConfigureAwait(false);
            }
            if (permission == AppManagement) return Unknown;
            return allowed switch { true => Granted, false => Denied, null when desktop == PermissionDesktop.Windows => Unknown, _ => Unavailable };
        }
        if (desktop == PermissionDesktop.Unsupported) return Unavailable;
        if (permission is AppManagement or Accessibility or InputMonitoring) return NotApplicable;
        if (desktop == PermissionDesktop.Windows) return Unknown;
        if (desktop == PermissionDesktop.Gnome && permission is Camera or Microphone && File.Exists("/usr/bin/gsettings"))
        {
            var result = await new HostServiceCommandRunner().RunAsync("/usr/bin/gsettings",
                ["get", "org.gnome.desktop.privacy", permission == Camera ? "disable-camera" : "disable-microphone"],
                TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            if (result.ExitCode == 0 && result.StandardOutput.Trim() == "true") return Denied;
        }
        // A global switch in the on position cannot establish device or portal
        // access. ScreenCast, for example, grants a particular session and source.
        return Unknown;
    }

    internal async Task<bool> OpenAsync(SystemPermissionTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = Page(target);
        if (page is null) return false;
        try
        {
            if (page.Uri is not null) return await launchUri(page.Uri);
            using var process = Process.Start(new ProcessStartInfo(GnomeSettings)
            {
                UseShellExecute = false, ArgumentList = { "privacy", "camera" },
            });
            return process is not null;
        }
        catch (Exception ex) when (AppPackageUiFaultPolicy.IsRecoverable(ex) && !token.IsCancellationRequested)
        {
            AppSessionLog.WriteError($"Could not open {page.Title} settings.", ex);
            return false;
        }
    }

    // Only a guide preference. No grant is cached, even within a single request.
    private string Marker(SystemPermissionTarget target) =>
        Path.Combine(stateRoot, $"setup-{desktop}-{target.Owner}-{target.Permission}");

    internal void SetAcknowledged(SystemPermissionTarget target, bool acknowledged)
    {
        Validate(target);
        AppLocalState.EnsureInitialized(stateRoot);
        var path = Marker(target);
        if (!acknowledged) File.Delete(path);
        else if (!File.Exists(path)) File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
    }
}
