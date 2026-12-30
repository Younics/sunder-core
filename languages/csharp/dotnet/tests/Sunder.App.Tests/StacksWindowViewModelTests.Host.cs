using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Sunder.App.Services;
using Sunder.App.Tests.TestSupport;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Core.TestSupport;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class StacksWindowViewModelTests
{
    [Fact]
    public Task HostLibraryRequiresExplicitSharingAndKeepsTheLocalCopyIndependent()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            using var temp = TemporaryDirectoryScope.Create("sunder-stack-library");
            var library = new LocalStackLibraryService(temp.GetPath("library"));
            var item = await library.ImportAsync(await CreateStackArchiveAsync(temp.RootPath, "research", "Research", includeFragment: true));
            var original = await File.ReadAllBytesAsync(item.LocalPath);
            var client = new FakeRuntimeApiClient();
            var model = CreateViewModel(temp.RootPath, new FakeRegistryApiClient(), library, runtimeApiClient: client);
            var window = new StacksWindow { DataContext = model };
            window.Show();
            try
            {
                model.ShowLocalCommand.Execute(null);
                await AsyncAssert.WaitForConditionAsync(() => !model.IsBusy && model.ShowSelectedDetails);
                await model.ReviewShareCommand.ExecuteAsync(null);
                var stale = Assert.IsType<StacksWindowViewModel.ShareStackReview>(model.ShareReview);
                await model.ShowHostCommand.ExecuteAsync(null);
                await model.ShareCommand.ExecuteAsync(stale);
                Assert.Empty(model.HostStacks);
                model.ShowLocalCommand.Execute(null);
                await model.ReviewShareCommand.ExecuteAsync(null);
                Assert.Equal(0, client.Shares);
                await model.ShareCommand.ExecuteAsync(model.ShareReview);
                Assert.True(model.ShowHostDetails, model.StatusText);
                Assert.Equal(1, client.Shares);
                var selected = Assert.Single(model.HostStacks);
                Assert.Equal(item.StackId, selected.Item.Id);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(original)), selected.Item.Sha256);
                window.ShowDetails();
                await ManagementWindowAssert.CheckLayoutsAsync(window, () =>
                    Assert.Single(window.GetVisualDescendants().OfType<Button>(), b =>
                        b.IsEffectivelyVisible && Equals(b.Content, "Remove from Host")), "host");
                var review = Directory.CreateDirectory(temp.GetPath("review"));
                await using var wizard = await model.PrepareHostStackUseAsync(selected, review.FullName, default);
                Assert.Equal("Research", wizard?.StackTitle);
                Assert.Equal(item.StackId, wizard!.StackSubtitle);
                model.ReviewHostRemovalCommand.Execute(null);
                await model.RefreshCommand.ExecuteAsync(null);
                await model.RemoveHostStackCommand.ExecuteAsync(selected);
                Assert.Single(model.HostStacks);
                model.ReviewHostRemovalCommand.Execute(null);
                await model.RemoveHostStackCommand.ExecuteAsync(model.RemoveReview);
                Assert.Empty(model.HostStacks);
                Assert.Equal(1, client.Removals);
                Assert.Equal(original, await File.ReadAllBytesAsync(Assert.Single(await library.ListAsync()).LocalPath));
                Assert.Equal("Research", model.Local.SelectedStack!.Name);
            }
            finally { window.CloseForShutdown(); }
        });

    private sealed partial class FakeRuntimeApiClient : IRuntimeStackLibraryClient
    {
        private readonly Guid _instance = Guid.NewGuid();
        private RuntimeStackLibraryItem? _shared;
        private byte[] _sharedBytes = [];
        public int Shares { get; private set; }
        public int Removals { get; private set; }

        public Task<RuntimeStackLibrarySnapshot> ListStackLibraryAsync(CancellationToken token)
            => Task.FromResult(new RuntimeStackLibrarySnapshot(_instance, _shared is null ? [] : [_shared]));

        public async Task<RuntimeStackLibraryItem> ShareStackAsync(Guid instance, string id, string sha256, string path, CancellationToken token)
        {
            Shares++;
            Assert.Equal(_instance, instance);
            _sharedBytes = await File.ReadAllBytesAsync(path, token);
            Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(_sharedBytes)));
            return _shared = new(id, "Research", Guid.NewGuid(), sha256, _sharedBytes.Length, 1, 1, null);
        }

        public Task<ContentDownloadDescriptor> OpenStackAsync(RuntimeStackLibrarySelection request, CancellationToken token)
        {
            Assert.Equal(new(_instance, _shared!.Id, _shared.Revision), request);
            var download = Guid.NewGuid().ToString("N");
            return Task.FromResult(new ContentDownloadDescriptor(download, _shared.Sha256, _shared.Bytes,
                "stack.sunderstack", "application/vnd.sunder.stack", $"downloads/{download}"));
        }

        public Task<RuntimeStackLibraryItem> RemoveStackAsync(RuntimeStackLibrarySelection request, CancellationToken token)
        {
            Removals++;
            var item = _shared!;
            Assert.Equal(new(_instance, item.Id, item.Revision), request);
            _shared = null;
            return Task.FromResult(item);
        }
    }
}
