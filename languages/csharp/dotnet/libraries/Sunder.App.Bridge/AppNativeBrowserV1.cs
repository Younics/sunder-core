using Avalonia.Controls;

namespace Sunder.App.Bridge;

/// <summary>Navigation actions that use this native tab's own session history.</summary>
public enum AppNativeBrowserHistoryActionV1
{
    Back,
    Forward,
    Reload,
}

/// <summary>Optional App service for embedding an isolated, interactive HTTP(S) tab in a package view.</summary>
public interface IAppNativeBrowserV1
{
    /// <summary>True if the package's admitted App target declares native browser tabs.</summary>
    bool IsAvailable { get; }

    /// <summary>Creates a new tab without access to the package web bridge or other tabs' data.</summary>
    Task<IAppNativeBrowserTabV1> CreateTabAsync(CancellationToken cancellationToken = default);
}

/// <summary>An App-owned native tab; properties and events belong to the App UI thread.</summary>
public interface IAppNativeBrowserTabV1 : IAsyncDisposable
{
    Control View { get; }
    Uri? Address { get; }
    long DocumentRevision { get; }
    bool IsNavigating { get; }
    bool IsAutomating { get; }
    event EventHandler? StateChanged;
    event Action<Uri>? NewTabRequested;

    /// <summary>Before first navigation, restricts the tab to an immutable set of HTML, CSS, JS and JSON files.
    /// Returns the private entry address. The tab cannot leave the snapshot or open other tabs.</summary>
    Task<Uri> SetLocalContentAsync(string entryPoint, IReadOnlyDictionary<string, string> files,
        CancellationToken cancellationToken = default);

    /// <summary>Navigates from the package's user interface. Unavailable during automation.</summary>
    Task NavigateAsync(Uri address, CancellationToken cancellationToken = default);

    /// <summary>Starts a user history action, or returns false when the target entry is unavailable.</summary>
    Task<bool> NavigateHistoryAsync(AppNativeBrowserHistoryActionV1 action, CancellationToken cancellationToken = default);

    /// <summary>Grants exclusive, revocable automation of the same tab displayed to the user.</summary>
    Task<T> AutomateAsync<T>(Func<IAppNativeBrowserAutomationV1, CancellationToken, Task<T>> run,
        CancellationToken cancellationToken = default);

    /// <summary>Requests cancellation and waits for accepted work to settle before restoring user input.</summary>
    Task TakeBackControlAsync();
}

/// <summary>Valid only for the duration of an accepted automation operation.</summary>
public interface IAppNativeBrowserAutomationV1
{
    Task NavigateAsync(Uri address);
    /// <summary>Runs a history action against the expected document and waits if a navigation was started.</summary>
    Task<bool> NavigateHistoryAsync(long expectedDocumentRevision, AppNativeBrowserHistoryActionV1 action);
    /// <summary>Evaluates a package-supplied expression against the expected settled document and returns its JSON value.</summary>
    Task<string?> EvaluateAsync(long expectedDocumentRevision, string expression);
    /// <summary>Captures the current viewport as a PNG when it is attached and visible.</summary>
    Task<byte[]> CaptureAsync(long expectedDocumentRevision, int maximumEdge = 1600);
}
