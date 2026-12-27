using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ForzaTelemetry.Core;

public sealed class CarDatabase
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly string _builtinPath;
    private readonly string _customPath;
    private readonly Lock _gate = new();

    private Dictionary<int, string> _builtin = [];
    private Dictionary<int, string> _custom = [];

    public CarDatabase(string builtinPath, string customPath)
    {
        _builtinPath = builtinPath;
        _customPath = customPath;
        Reload();
    }

    public void Reload()
    {
        Dictionary<int, string> builtin = ReadJsonSafe(_builtinPath);
        Dictionary<int, string> custom = ReadJsonSafe(_customPath);
        lock (_gate)
        {
            _builtin = builtin;
            _custom = custom;
        }
    }

    public CarInfoDto? Lookup(int ordinal)
    {
        if (ordinal <= 0)
            return null;

        lock (_gate)
        {
            if (_custom.TryGetValue(ordinal, out string? customName))
                return new CarInfoDto(ordinal, customName, true);
            if (_builtin.TryGetValue(ordinal, out string? builtinName))
                return new CarInfoDto(ordinal, builtinName, false);
            return null;
        }
    }

    public CarInfoDto SetCustom(int ordinal, string? name)
    {
        if (ordinal <= 0)
            throw new ArgumentOutOfRangeException(nameof(ordinal), "Invalid CarOrdinal");

        string cleaned = NormalizeName(name);
        if (cleaned.Length == 0)
            throw new ArgumentException("Car name cannot be empty", nameof(name));

        lock (_gate)
        {
            _custom[ordinal] = cleaned;
            SaveCustomLocked();
        }
        return new CarInfoDto(ordinal, cleaned, true);
    }

    public CarInfoDto? RemoveCustom(int ordinal)
    {
        lock (_gate)
        {
            if (_custom.Remove(ordinal))
                SaveCustomLocked();

            if (ordinal <= 0)
                return null;
            if (_builtin.TryGetValue(ordinal, out string? builtinName))
                return new CarInfoDto(ordinal, builtinName, false);
            return null;
        }
    }

    public Dictionary<string, string> GetAllCustom()
    {
        lock (_gate)
        {
            var result = new Dictionary<string, string>(_custom.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<int, string> kv in _custom)
                result[kv.Key.ToString(CultureInfo.InvariantCulture)] = kv.Value;
            return result;
        }
    }

    public CarDbStatsDto GetStats()
    {
        lock (_gate)
        {
            int builtinCount = _builtin.Count;
            int customCount = _custom.Count;
            int extraCustom = 0;
            foreach (int key in _custom.Keys)
            {
                if (!_builtin.ContainsKey(key))
                    extraCustom++;
            }
            return new CarDbStatsDto(builtinCount, customCount, builtinCount + extraCustom);
        }
    }

    private static string NormalizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string trimmed = raw.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, 80));
        bool prevSpace = false;
        foreach (char ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
            if (sb.Length >= 80)
                break;
        }
        return sb.ToString().Trim();
    }

    private static Dictionary<int, string> ReadJsonSafe(string filePath)
    {
        var map = new Dictionary<int, string>();
        try
        {
            if (!File.Exists(filePath))
                return map;

            string json = File.ReadAllText(filePath, Utf8NoBom);
            Dictionary<string, string>? raw = JsonSerializer.Deserialize(json, TelemetryJsonContext.Default.DictionaryStringString);
            if (raw is null)
                return map;

            foreach (KeyValuePair<string, string> kv in raw)
            {
                if (int.TryParse(kv.Key, out int id) && id > 0 && !string.IsNullOrWhiteSpace(kv.Value))
                    map[id] = kv.Value;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[carDb] Failed to load {filePath}: {ex.Message}");
        }
        return map;
    }

    private void SaveCustomLocked()
    {
        string? dir = Path.GetDirectoryName(_customPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var keys = new List<int>(_custom.Keys);
        keys.Sort();
        var sorted = new Dictionary<string, string>(keys.Count, StringComparer.Ordinal);
        foreach (int k in keys)
            sorted[k.ToString(CultureInfo.InvariantCulture)] = _custom[k];

        string tmp = $"{_customPath}.tmp";
        string json = JsonSerializer.Serialize(sorted, TelemetryPrettyJsonContext.Default.DictionaryStringString) + "\n";
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, _customPath, overwrite: true);
    }
}
