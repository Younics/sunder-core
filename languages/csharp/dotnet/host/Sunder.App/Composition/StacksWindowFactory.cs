using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Composition;

public sealed class StacksWindowFactory(
    LocalStackLibraryService localStackLibrary,
    IRuntimeApiClientFactory runtimeApiClientFactory,
    RuntimeConnectionState connectionState,
    RegistryPackageInstallService registryPackageInstallService,
    StackWizardWindowFactory stackWizardWindowFactory,
    ShellStateService shellStateService,
    ShellState shellState,
    RemoteImageService remoteImageService)
{
    internal StacksWindow Create(
        Func<RuntimePackageStamp, CancellationToken, Task> waitUntilPresentationAppliedAsync,
        RegistryPackageInstallService? packageInstallService = null)
    {
        var window = new StacksWindow(shellStateService, shellState, stackWizardWindowFactory);
        window.DataContext = new StacksWindowViewModel(
            localStackLibrary,
            new StackArchivePicker(window),
            runtimeApiClientFactory.CreateClient<IRuntimeStacksClient>(),
            packageInstallService ?? registryPackageInstallService,
            waitUntilPresentationAppliedAsync,
            remoteImageService: remoteImageService)
        {
            BindHostReview = () => StackLibrarySession.Bind(connectionState),
        };
        return window;
    }
}
