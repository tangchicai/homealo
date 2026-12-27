using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Homealo.Core;

public static class AtomicJsonFileStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static T LoadOrDefault<T>(string filePath, JsonTypeInfo<T> typeInfo, Func<T> defaultFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(defaultFactory);

        if (!File.Exists(filePath))
            return defaultFactory();

        try
        {
            string json = File.ReadAllText(filePath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(json))
                return defaultFactory();

            return JsonSerializer.Deserialize(json, typeInfo) ?? defaultFactory();
        }
        catch
        {
            return defaultFactory();
        }
    }

    public static void Save<T>(string filePath, T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(typeInfo);

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(value, typeInfo) + "\n";
        try
        {
            File.WriteAllText(tmpPath, json, Utf8NoBom);
            File.Move(tmpPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }
}

public sealed class SettingsStore
{
    private readonly string _filePath;
    private readonly Lock _gate = new();
    private HomealoSettings _current;

    public SettingsStore(string filePath)
    {
        _filePath = filePath;
        _current = AtomicJsonFileStore.LoadOrDefault(_filePath, HomealoCoreJsonContext.Default.HomealoSettings, static () => new HomealoSettings());
    }

    public event Action<HomealoSettings>? SettingsSaved;

    public HomealoSettings Current
    {
        get { lock (_gate) return _current; }
    }

    public void Save(HomealoSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            _current = settings;
            AtomicJsonFileStore.Save(_filePath, settings, HomealoCoreJsonContext.Default.HomealoSettings);
        }
        SettingsSaved?.Invoke(settings);
    }

    public HomealoSettings Reload()
    {
        lock (_gate)
        {
            _current = AtomicJsonFileStore.LoadOrDefault(_filePath, HomealoCoreJsonContext.Default.HomealoSettings, static () => new HomealoSettings());
            return _current;
        }
    }
}
