using Avalonia.Controls;
using System.Runtime.Loader;

namespace Sunder.Sdk.Avalonia.Hosting;

// Only objects constructed by this factory belong to the view. In particular
// the current DataContext can be replaced, inherited, or borrowed from DI.
internal sealed class AppViewLifetime : IAsyncDisposable
{
    private readonly Lazy<Task> _release;
    internal AppViewLifetime() => _release = new(ReleaseAsync);
    internal Control? View { get; set; }
    internal object? Model { get; set; }

    public ValueTask DisposeAsync() => new(_release.Value);

    private async Task ReleaseAsync()
    {
        if ((View ?? Model) is not { } owned) return;
        using var resolution = AssemblyLoadContext.EnterContextualReflection(owned.GetType().Assembly);
        // Start on the dispatcher and keep its context across asynchronous cleanup.
        try { await DisposeOwnedAsync(View); }
        catch (Exception viewError)
        {
            // A model failure must not hide a fatal control failure from the App.
            try { await DisposeOwnedAsync(Model); }
            catch (Exception modelError) { throw new AggregateException(viewError, modelError); }
            throw;
        }
        await DisposeOwnedAsync(Model);
    }

    private static ValueTask DisposeOwnedAsync(object? value)
    {
        if (value is IAsyncDisposable asynchronous) return asynchronous.DisposeAsync();
        if (value is IDisposable disposable) disposable.Dispose();
        return ValueTask.CompletedTask;
    }
}
