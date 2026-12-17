using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Sunder.App.Services;
using Sunder.App.ViewModels;

namespace Sunder.App.Views;

public partial class PackageCapabilityConsentWindow : Window
{
    public PackageCapabilityConsentWindow()
    {
        InitializeComponent();
    }

    public PackageCapabilityConsentWindow(PackageCapabilityConsentViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    internal async Task<bool> ReviewUpdatesAsync(Window owner,
        Func<CancellationToken, Task<RegistryPackageChangePreflight>> prepare, CancellationToken token)
    {
        Title = "Update All";
        PreparingReview.IsVisible = true;
        ReviewContent.IsVisible = false;
        ApproveButton.IsVisible = false;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var previewToken = lifetime.Token;
        var result = ShowDialog<bool>(owner);
        using var closeOnCancellation = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close(false);
        }));
        _ = LoadPreviewAsync();
        try { return await result.WaitAsync(token); }
        finally { await lifetime.CancelAsync(); }

        async Task LoadPreviewAsync()
        {
            try
            {
                await new ShellUiWorkScheduler().RunBelowInputPriorityAsync(async cancellationToken =>
                {
                    var review = await prepare(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsVisible) return;
                    DataContext = new PackageCapabilityConsentViewModel(review);
                    PreparingReview.IsVisible = false;
                    ReviewContent.IsVisible = true;
                    ApproveButton.IsVisible = true;
                }, previewToken);
            }
            catch (OperationCanceledException) when (previewToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                AppSessionLog.WriteError("Could not prepare the Update All review.", error);
                if (!IsVisible || previewToken.IsCancellationRequested) return;
                PreparationProgress.IsVisible = false;
                PreparationStatus.Text = $"Could not check for updates. {error.Message}";
            }
        }
    }

    private void CancelButton_OnClick(object? sender, RoutedEventArgs e) => Close(false);

    private void ApproveButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PackageCapabilityConsentViewModel) Close(true);
    }
}
