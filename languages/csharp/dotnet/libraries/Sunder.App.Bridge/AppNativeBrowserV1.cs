using Avalonia.Controls;

namespace Sunder.App.Bridge;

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

    /// <summary>Navigates from the package's user interface. Unavailable during automation.</summary>
    Task NavigateAsync(Uri address, CancellationToken cancellationToken = default);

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
    /// <summary>Evaluates a package-supplied expression against the expected settled document and returns its JSON value.</summary>
    Task<string?> EvaluateAsync(long expectedDocumentRevision, string expression);
    /// <summary>Captures the current viewport as a PNG when it is attached and visible.</summary>
    Task<byte[]> CaptureAsync(long expectedDocumentRevision, int maximumEdge = 1600);
}
