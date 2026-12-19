using Avalonia.Controls;
using Sunder.Sdk.Compatibility;

namespace Sunder.Sdk.Avalonia;

/// <summary>Opens activation-owned native browser tabs for managed App package views.</summary>
[SunderSdkCapability(SunderSdkCapabilities.NativeBrowserTabsV1)]
public interface IPackageNativeBrowser
{
    /// <summary>Creates an isolated tab with no package web bridge.</summary>
    Task<IPackageNativeBrowserTab> CreateTabAsync(CancellationToken cancellationToken = default);
}

/// <summary>A history operation on the current native tab.</summary>
[SunderSdkCapability(SunderSdkCapabilities.NativeBrowserTabsV1)]
public enum PackageBrowserHistoryAction
{
    /// <summary>Return to the previous entry.</summary>
    Back,
    /// <summary>Advance to the next entry.</summary>
    Forward,
    /// <summary>Reload the current entry.</summary>
    Reload,
}

/// <summary>An isolated tab owned by this App activation. Access its properties and events on the UI thread.</summary>
[SunderSdkCapability(SunderSdkCapabilities.NativeBrowserTabsV1)]
public interface IPackageNativeBrowserTab : IAsyncDisposable
{
    /// <summary>The live page control. Attach it to a visible view before automating.</summary>
    Control View { get; }
    /// <summary>The last successfully loaded address, or null when no document is available.</summary>
    Uri? Address { get; }
    /// <summary>Changes when a navigation starts, including on reload.</summary>
    long DocumentRevision { get; }
    /// <summary>Whether the browser is loading a document.</summary>
    bool IsNavigating { get; }
    /// <summary>Whether automation owns page input, including while it drains.</summary>
    bool IsAutomating { get; }
    /// <summary>Raised when navigation or input ownership changes.</summary>
    event EventHandler? StateChanged;
    /// <summary>Raised for an HTTP(S) popup request. No tab opens automatically.</summary>
    event Action<Uri>? NewTabRequested;
    /// <summary>Restrict a new tab to a snapshot of up to 25 HTML, JS, CSS or JSON files totaling 1 MiB of UTF-8 text.
    /// Returns its private entry address for navigation. A local tab cannot leave this snapshot or open popups.</summary>
    Task<Uri> SetLocalContentAsync(string entryPoint, IReadOnlyDictionary<string, string> files, CancellationToken cancellationToken = default);
    /// <summary>Start user navigation while the user owns the tab.</summary>
    Task NavigateAsync(Uri address, CancellationToken cancellationToken = default);
    /// <summary>Start a user history action, returning false if the entry is unavailable.</summary>
    Task<bool> NavigateHistoryAsync(PackageBrowserHistoryAction action, CancellationToken cancellationToken = default);
    /// <summary>Give the callback exclusive control of the displayed tab. Honor its cancellation token on hand-back.</summary>
    Task<T> AutomateAsync<T>(Func<IPackageNativeBrowserAutomation, CancellationToken, Task<T>> run, CancellationToken cancellationToken = default);
    /// <summary>Cancel automation and wait for accepted work to settle before restoring user input.</summary>
    Task TakeBackControlAsync();
}

/// <summary>Exclusive operations valid only within one tab's automation callback.</summary>
[SunderSdkCapability(SunderSdkCapabilities.NativeBrowserTabsV1)]
public interface IPackageNativeBrowserAutomation
{
    /// <summary>Navigate and wait for the document.</summary>
    Task NavigateAsync(Uri address);
    /// <summary>Perform a history action on the expected document and wait if it started.</summary>
    Task<bool> NavigateHistoryAsync(long expectedDocumentRevision, PackageBrowserHistoryAction action);
    /// <summary>Evaluate an expression against the expected document and return its JSON result.</summary>
    Task<string?> EvaluateAsync(long expectedDocumentRevision, string expression);
    /// <summary>Capture the attached page viewport as PNG.</summary>
    Task<byte[]> CaptureAsync(long expectedDocumentRevision, int maximumEdge = 1600);
}
