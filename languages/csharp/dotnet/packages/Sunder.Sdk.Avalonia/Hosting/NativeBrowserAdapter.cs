using Avalonia.Controls;
using Sunder.App.Bridge;

namespace Sunder.Sdk.Avalonia.Hosting;

internal sealed class NativeBrowserAdapter(IAppNativeBrowserV1 browser) : IPackageNativeBrowser
{
    public async Task<IPackageNativeBrowserTab> CreateTabAsync(CancellationToken cancellationToken)
        => new Tab(await browser.CreateTabAsync(cancellationToken));

    private static AppNativeBrowserHistoryActionV1 History(PackageBrowserHistoryAction action) => action switch
    {
        PackageBrowserHistoryAction.Back => AppNativeBrowserHistoryActionV1.Back,
        PackageBrowserHistoryAction.Forward => AppNativeBrowserHistoryActionV1.Forward,
        PackageBrowserHistoryAction.Reload => AppNativeBrowserHistoryActionV1.Reload,
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    private sealed class Tab : IPackageNativeBrowserTab
    {
        internal IAppNativeBrowserTabV1 Inner { get; }

        internal Tab(IAppNativeBrowserTabV1 tab)
        {
            Inner = tab;
            tab.StateChanged += OnStateChanged;
            tab.NewTabRequested += OnNewTabRequested;
        }

        public Control View => Inner.View;
        public Uri? Address => Inner.Address;
        public long DocumentRevision => Inner.DocumentRevision;
        public bool IsNavigating => Inner.IsNavigating;
        public bool IsAutomating => Inner.IsAutomating;
        public event EventHandler? StateChanged;
        public event Action<Uri>? NewTabRequested;
        private void OnStateChanged(object? sender, EventArgs args) => StateChanged?.Invoke(this, args);
        private void OnNewTabRequested(Uri uri) => NewTabRequested?.Invoke(uri);
        public Task<Uri> SetLocalContentAsync(string entryPoint, IReadOnlyDictionary<string, string> files, CancellationToken cancellationToken)
            => Inner.SetLocalContentAsync(entryPoint, files, cancellationToken);
        public Task NavigateAsync(Uri address, CancellationToken cancellationToken) => Inner.NavigateAsync(address, cancellationToken);
        public Task<bool> NavigateHistoryAsync(PackageBrowserHistoryAction action, CancellationToken cancellationToken)
            => Inner.NavigateHistoryAsync(History(action), cancellationToken);
        public Task<T> AutomateAsync<T>(Func<IPackageNativeBrowserAutomation, CancellationToken, Task<T>> run, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(run);
            return Inner.AutomateAsync((owner, stop) => run(new Automation(owner), stop), cancellationToken);
        }
        public Task TakeBackControlAsync() => Inner.TakeBackControlAsync();

        public ValueTask DisposeAsync()
        {
            Inner.StateChanged -= OnStateChanged;
            Inner.NewTabRequested -= OnNewTabRequested;
            return Inner.DisposeAsync();
        }
    }

    private sealed class Automation(IAppNativeBrowserAutomationV1 owner) : IPackageNativeBrowserAutomation
    {
        public Task NavigateAsync(Uri address) => owner.NavigateAsync(address);
        public Task<bool> NavigateHistoryAsync(long expectedDocumentRevision, PackageBrowserHistoryAction action)
            => owner.NavigateHistoryAsync(expectedDocumentRevision, History(action));
        public Task<string?> EvaluateAsync(long expectedDocumentRevision, string expression)
            => owner.EvaluateAsync(expectedDocumentRevision, expression);
        public Task<byte[]> CaptureAsync(long expectedDocumentRevision, int maximumEdge)
            => owner.CaptureAsync(expectedDocumentRevision, maximumEdge);
    }
}
