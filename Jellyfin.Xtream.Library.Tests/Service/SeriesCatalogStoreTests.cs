using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Service.Models;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

/// <summary>
/// Tests for <see cref="SeriesCatalogStore"/>.
/// </summary>
public class SeriesCatalogStoreTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly SeriesCatalogStore _store;

    public SeriesCatalogStoreTests()
    {
        _tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "xtream-series-catalog-tests-" + Guid.NewGuid());

        var appPaths = new Mock<IServerApplicationPaths>();
        appPaths.Setup(p => p.DataPath).Returns(_tempDirectory);

        _store = new SeriesCatalogStore(
            appPaths.Object,
            NullLogger<SeriesCatalogStore>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task LoadAsync_WhenCatalogDoesNotExist_ReturnsNull()
    {
        var result = await _store.LoadAsync(
            "0-test",
            CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task SaveAsync_ThenLoadAsync_RoundTripsCatalog()
    {
        var snapshot = CreateCatalog();

        await _store.SaveAsync(snapshot, CancellationToken.None);
        var loaded = await _store.LoadAsync(
            snapshot.ProviderKey,
            CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(snapshot.Version, loaded.Version);
        Assert.Equal(snapshot.ProviderKey, loaded.ProviderKey);
        Assert.Equal(snapshot.CreatedAt, loaded.CreatedAt);

        Assert.Equal("Documentary", loaded.Categories[10]);
        Assert.Equal("US Series", loaded.Categories[20]);

        var goldRush = loaded.Series[12345];
        Assert.Equal(12345, goldRush.SeriesId);
        Assert.Equal("Gold Rush", goldRush.Name);
        Assert.Equal("http://example.test/gold-rush.jpg", goldRush.Cover);
        Assert.Contains(10, goldRush.CategoryIds);
        Assert.Contains(20, goldRush.CategoryIds);
    }

    [Fact]
    public async Task SaveAsync_Twice_SecondCatalogWins()
    {
        var first = CreateCatalog();

        await _store.SaveAsync(first, CancellationToken.None);

        var second = CreateCatalog();
        second.Series[12345].Name = "Gold Rush Updated";
        second.Series[99999] = new SeriesCatalogEntry
        {
            SeriesId = 99999,
            Name = "Parker's Trail",
        };

        await _store.SaveAsync(second, CancellationToken.None);

        var loaded = await _store.LoadAsync(
            second.ProviderKey,
            CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal("Gold Rush Updated", loaded.Series[12345].Name);
        Assert.True(loaded.Series.ContainsKey(99999));
    }

    [Fact]
    public async Task SaveAsync_PreservesMultipleCategoryIds()
    {
        var snapshot = CreateCatalog();
        snapshot.Series[12345].CategoryIds = [10, 20, 30];

        await _store.SaveAsync(snapshot, CancellationToken.None);

        var loaded = await _store.LoadAsync(
            snapshot.ProviderKey,
            CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(3, loaded.Series[12345].CategoryIds.Count);
        Assert.Contains(10, loaded.Series[12345].CategoryIds);
        Assert.Contains(20, loaded.Series[12345].CategoryIds);
        Assert.Contains(30, loaded.Series[12345].CategoryIds);
    }

    [Fact]
    public void PluginServiceRegistrator_RegistersSeriesCatalogStoreAsSingleton()
    {
        var appPaths = new Mock<IServerApplicationPaths>();
        appPaths.Setup(paths => paths.DataPath).Returns(_tempDirectory);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(appPaths.Object);
        new PluginServiceRegistrator().RegisterServices(
            services,
            new Mock<IServerApplicationHost>().Object);

        using var serviceProvider = services.BuildServiceProvider();

        var first = serviceProvider.GetRequiredService<SeriesCatalogStore>();
        var second = serviceProvider.GetRequiredService<SeriesCatalogStore>();
        var catalogService = serviceProvider.GetRequiredService<ISeriesCatalogStore>();

        Assert.Same(first, second);
        Assert.Same(first, catalogService);
    }

    private static SeriesCatalogSnapshot CreateCatalog()
    {
        return new SeriesCatalogSnapshot
        {
            ProviderKey = "0-test",
            CreatedAt = new DateTime(2026, 10, 18, 7, 0, 0, DateTimeKind.Utc),
            Categories =
            {
                [10] = "Documentary",
                [20] = "US Series",
                [30] = "Discovery",
            },
            Series =
            {
                [12345] = new SeriesCatalogEntry
                {
                    SeriesId = 12345,
                    Name = "Gold Rush",
                    Cover = "http://example.test/gold-rush.jpg",
                    CategoryIds = [10, 20],
                },
            },
        };
    }
}
