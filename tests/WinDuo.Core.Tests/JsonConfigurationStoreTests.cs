using WinDuo.Core.Domain;
using WinDuo.Core.Services;
using Xunit;

namespace WinDuo.Core.Tests;

public sealed class JsonConfigurationStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winduo-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task Load_MissingFile_WritesDefaults()
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var config = await store.LoadAsync();

        Assert.True(File.Exists(store.FilePath));
        Assert.Equal(1, config.SchemaVersion);
        var profile = Assert.Single(config.Profiles);
        Assert.Equal(DisplayProfile.PoCBaseline, profile.Display);
        Assert.Equal(ColorMode.Sdr, profile.Display.ColorMode);
    }

    [Fact]
    public async Task SaveThenLoad_RoundTrips()
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        var original = WinDuoConfiguration.CreateDefault(_dir) with { MaxConsecutiveRecoveries = 7, IdleGpuReleaseTimeout = TimeSpan.FromSeconds(45) };
        await store.SaveAsync(original);

        var loaded = await store.LoadAsync();

        Assert.Equal(7, loaded.MaxConsecutiveRecoveries);
        Assert.Equal(TimeSpan.FromSeconds(45), loaded.IdleGpuReleaseTimeout);
        Assert.Equal(original.Profiles[0], loaded.Profiles[0]);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp.*"));
    }

    [Fact]
    public async Task Save_WritesEnumsAsStrings()
    {
        var store = new JsonConfigurationStore(Path.Combine(_dir, "winduo.json"));
        await store.SaveAsync(WinDuoConfiguration.CreateDefault(_dir));
        string json = await File.ReadAllTextAsync(store.FilePath);
        Assert.Contains("\"Sdr\"", json, StringComparison.Ordinal);
    }
}
