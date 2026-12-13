using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Sunder.Sdk.Avalonia.Hosting;

/// <summary>Registers the constructors selected by Sunder.Package.Build for a managed App view.</summary>
public static class GeneratedAppView
{
    /// <summary>Registers a view that manages its own bindings.</summary>
    public static void Register<TView>(IServiceCollection services, Func<IServiceProvider, TView> createView)
        where TView : Control
    {
        services.TryAddTransient(createView);
        services.TryAddSingleton(new AppViewFactory<TView>((provider, _) => createView(provider)));
    }

    /// <summary>Registers a view and its per-view model. The view borrows the model.</summary>
    public static void Register<TView, TModel>(IServiceCollection services, Func<IServiceProvider, TModel> createModel,
        Func<IServiceProvider, TModel, TView> createView) where TView : Control where TModel : class
    {
        // Direct resolutions remain ordinary container-owned transients. The App
        // cache uses the same constructors without giving DI the objects it owns.
        services.TryAddTransient(createModel);
        services.TryAddTransient(provider =>
        {
            var model = provider.GetRequiredService<TModel>();
            var view = createView(provider, model);
            view.DataContext = model;
            return view;
        });
        services.TryAddSingleton(new AppViewFactory<TView>((provider, lifetime) =>
        {
            var model = createModel(provider);
            lifetime.Model = model;
            return createView(provider, model);
        }));
    }
}

internal sealed record AppViewFactory<TView>(Func<IServiceProvider, AppViewLifetime, TView> Create) where TView : Control;
