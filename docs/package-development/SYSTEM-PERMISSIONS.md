# System permissions

Ask when the user chooses a feature that needs system access. For example,
a screen-sharing view can check Screen Recording when the user selects **Share
screen**. Installation establishes package trust. Sunder adds no per-package
approval dialog. The OS controls access, and existing Agent tool approvals still
apply.

Choose the process that performs the work. `Supervisor` (the default) checks
the local App-managed Sunder Supervisor. `Desktop` checks the Sunder desktop
process. Neither result proves access for a child process, a browser origin or a
remote machine. A Worker can report an access failure through the package's
own API. Offer setup from a visible App view; a headless Worker cannot open it.

## Avalonia

Inject `IPackageSystemPermissions` from `Sunder.Sdk.Abstractions` into your
App view model. The build infers `system-permissions.v1`. Call `RequestAsync`
on the UI thread from the initiating button or key handler:

```csharp
public sealed class SharingViewModel(IPackageSystemPermissions permissions)
{
    public async Task<SystemPermissionResult> CheckScreenAccessAsync(CancellationToken token)
    {
        var results = await permissions.RequestAsync(
            [new(SystemPermission.ScreenRecording, SystemPermissionOwner.Desktop)],
            cancellationToken: token);
        return results[0];
    }
}
```

## Web

Set `"systemPermissions": true` inside the `app` object in `sunder.package.json`.
Use the browser SDK in your package document. External websites in native tabs
have no access to the service.

```ts
import { getSunder } from "@younics/sunder-sdk/browser";

export async function checkScreenAccess(signal: AbortSignal) {
  const permissions = getSunder().systemPermissions;
  if (!permissions) throw new Error("System permission checks are unavailable.");
  const [result] = await permissions.request(
    [{ permission: "screenRecording", owner: "desktop" }], { signal });
  return result;
}
```

## Handling the result

- `CheckAsync` / `check` silently checks one target. `RequestAsync` / `request`
  checks 1–12 distinct permission and owner pairs and returns results in input
  order. Group related controls in one call. Already satisfied requests stay
  silent. Otherwise the App can show one guide for the applicable controls and
  checks again on dismissal.
- `OpenSettingsAsync` / `openSettings` opens a known system page for one target.
  A `true` result only confirms launch. The guide handles page selection and the
  macOS drag helper for you.
- Only a recent interaction in a current, visible package view can open UI.
  Calling at startup or without input returns observations or `false` and never
  schedules a popup. Cancel pending work when the user abandons the action.
- Only `Granted` confirms OS access at check time. Handle failures of the real
  operation even then. `Denied` means access is currently missing. `Unknown`
  means there is no conclusive check. `Unavailable` means the owner or required
  integration is unavailable. `NotApplicable` means the OS has no corresponding
  persistent control. The web API uses lower camel case, e.g. `notApplicable`.
- `CanOpenSettings` reports whether the App can offer a page. For controls the OS
  cannot verify, **Done** records `SetupAcknowledged` for this profile, platform,
  owner and control across packages and upgrades. Acknowledgement never grants
  access. After a real failure, let the user revisit that control with
  `afterAccessDenied: true`. Never automatically replay a sensitive operation.

## Platform behavior

| Platform | Checks and setup |
| --- | --- |
| macOS | Accessibility, Screen Recording and Input Monitoring use non-prompting checks in the selected process. [App Management](../SUNDER-HOST-SERVICE.md#app-management-on-macos) for the Supervisor on macOS 13+ returns `Unknown` even after setup. The signed products lack camera and microphone capture entitlements, so those targets return `Unavailable`. |
| Windows | Camera and Microphone use `AppCapability.CheckAccess` when available. Inconclusive results remain `Unknown`. Settings links cover camera, microphone and screen capture. Windows may apply a switch to multiple desktop apps. |
| Linux | A disabled GNOME camera or microphone privacy switch reports `Denied`. GNOME can open the camera panel. Other desktops and per-session portal decisions can return `Unknown` without a Settings link. Use the relevant desktop portal for the actual operation. |

Windows UAC and Linux administrative authorization apply to specific operations.
Sunder does not elevate a package or model them as App Management grants.
