using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui.Abstractions;

namespace BinBack.App.Services;

/// <summary>Resolves the NavigationView's pages from the DI container (pages are registered as singletons).</summary>
public sealed class ServicePageProvider(IServiceProvider services) : INavigationViewPageProvider
{
    public object? GetPage(Type pageType) => services.GetService(pageType);
}
