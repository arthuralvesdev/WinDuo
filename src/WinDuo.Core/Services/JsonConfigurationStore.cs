using System.Text.Json;
using System.Text.Json.Serialization;
using WinDuo.Core.Abstractions;
using WinDuo.Core.Domain;

namespace WinDuo.Core.Services;

public sealed class JsonConfigurationStore : IConfigurationStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _filePath;

    public JsonConfigurationStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    public string FilePath => _filePath;

    public async Task<WinDuoConfiguration> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath))
        {
            string? directory = Path.GetDirectoryName(_filePath);
            WinDuoConfiguration defaults = WinDuoConfiguration.CreateDefault(directory);
            await SaveAsync(defaults, cancellationToken);
            return defaults;
        }

        await using FileStream stream = File.OpenRead(_filePath);
        WinDuoConfiguration? loaded = await JsonSerializer.DeserializeAsync<WinDuoConfiguration>(
            stream,
            SerializerOptions,
            cancellationToken);

        return loaded ?? WinDuoConfiguration.CreateDefault(Path.GetDirectoryName(_filePath));
    }

    public async Task SaveAsync(WinDuoConfiguration configuration, CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_filePath}.tmp.{Guid.NewGuid():N}";
        await using (FileStream stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, configuration, SerializerOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        File.Move(tempPath, _filePath, overwrite: true);
    }
}
