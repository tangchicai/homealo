using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ForzaTelemetry.Core;

public sealed class DriverRegistry
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly string _filePath;
    private readonly Dictionary<string, string> _envDefaults;
    private readonly Lock _gate = new();
    private Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);

    public DriverRegistry(string filePath, string? envAliases = null)
    {
        _filePath = filePath;
        _envDefaults = ParseEnvAliases(envAliases);
        Reload();
    }

    public static string NormalizeDriverId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "127.0.0.1";

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("demo-", StringComparison.OrdinalIgnoreCase))
            return trimmed.ToLowerInvariant();

        if (trimmed.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed.Substring(7);

        if (IPAddress.TryParse(trimmed, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            if (ip.Equals(IPAddress.IPv6Loopback))
                return "127.0.0.1";
            return ip.ToString();
        }

        return trimmed;
    }

    public static string NormalizeIpAddress(IPAddress? address)
    {
        if (address is null)
            return "127.0.0.1";

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.Equals(IPAddress.IPv6Loopback))
            return "127.0.0.1";
        return address.ToString();
    }

    public static bool IsLoopbackAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed.Substring(7);

        if (IPAddress.TryParse(trimmed, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            return IPAddress.IsLoopback(ip);
        }

        return trimmed is "::1" || trimmed.StartsWith("127.", StringComparison.Ordinal);
    }

    public static bool IsLoopbackAddress(IPAddress? address)
    {
        if (address is null)
            return false;

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }

    public void Reload()
    {
        Dictionary<string, string> loaded = ReadFileSafe(_filePath);
        lock (_gate)
        {
            _aliases = loaded;
        }
    }

    public (string Name, bool HasCustomName) ResolveName(string driverId, bool isDemo = false)
    {
        string id = NormalizeDriverId(driverId);
        lock (_gate)
        {
            if (_aliases.TryGetValue(id, out string? custom) && !string.IsNullOrWhiteSpace(custom))
                return (custom, true);
            if (_envDefaults.TryGetValue(id, out string? envName) && !string.IsNullOrWhiteSpace(envName))
                return (envName, true);
        }

        if (isDemo)
        {
            return id switch
            {
                "demo-1" => ("DEMO A", false),
                "demo-2" => ("DEMO B", false),
                _ => (id.ToUpperInvariant(), false)
            };
        }

        if (id == "127.0.0.1")
            return ("本机", false);

        return (id, false);
    }

    public (string Id, string Name, bool HasCustomName) SetAlias(string? rawId, string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawId))
            throw new ArgumentException("Driver ID cannot be empty", nameof(rawId));

        string id = NormalizeDriverId(rawId);
        string cleaned = CleanNickname(rawName);
        if (cleaned.Length == 0)
            throw new ArgumentException("Driver nickname cannot be empty", nameof(rawName));

        lock (_gate)
        {
            _aliases[id] = cleaned;
            SaveLocked();
        }
        return (id, cleaned, true);
    }

    public (string Id, string Name, bool HasCustomName) RemoveAlias(string? rawId)
    {
        string id = NormalizeDriverId(rawId);
        lock (_gate)
        {
            if (_aliases.Remove(id))
                SaveLocked();
        }
        (string name, bool hasCustom) = ResolveName(id, id.StartsWith("demo-", StringComparison.Ordinal));
        return (id, name, hasCustom);
    }

    public Dictionary<string, string> GetAllAliases()
    {
        lock (_gate)
        {
            var merged = new Dictionary<string, string>(_envDefaults.Count + _aliases.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in _envDefaults)
                merged[kv.Key] = kv.Value;
            foreach (KeyValuePair<string, string> kv in _aliases)
                merged[kv.Key] = kv.Value;
            return merged;
        }
    }

    private static string CleanNickname(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string trimmed = raw.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, 32));
        bool prevSpace = false;
        foreach (char ch in trimmed)
        {
            if (char.IsControl(ch))
                continue;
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
            if (sb.Length >= 32)
                break;
        }
        return sb.ToString().Trim();
    }

    private static Dictionary<string, string> ParseEnvAliases(string? envValue)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(envValue))
            return map;

        foreach (string entry in envValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = entry.IndexOf('=');
            if (eq <= 0 || eq >= entry.Length - 1)
                continue;
            string id = NormalizeDriverId(entry.Substring(0, eq));
            string name = CleanNickname(entry.Substring(eq + 1));
            if (name.Length > 0)
                map[id] = name;
        }
        return map;
    }

    private static Dictionary<string, string> ReadFileSafe(string filePath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(filePath))
                return map;

            string json = File.ReadAllText(filePath, Utf8NoBom);
            Dictionary<string, string>? parsed = JsonSerializer.Deserialize(json, TelemetryJsonContext.Default.DictionaryStringString);
            if (parsed is null)
                return map;

            foreach (KeyValuePair<string, string> kv in parsed)
            {
                string id = NormalizeDriverId(kv.Key);
                string name = CleanNickname(kv.Value);
                if (name.Length > 0)
                    map[id] = name;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[drivers] Failed to load {filePath}: {ex.Message}");
        }
        return map;
    }

    private void SaveLocked()
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var keys = new List<string>(_aliases.Keys);
        keys.Sort(StringComparer.OrdinalIgnoreCase);
        var sorted = new Dictionary<string, string>(keys.Count, StringComparer.OrdinalIgnoreCase);
        foreach (string k in keys)
            sorted[k] = _aliases[k];

        string tmp = $"{_filePath}.tmp";
        string json = JsonSerializer.Serialize(sorted, TelemetryPrettyJsonContext.Default.DictionaryStringString) + "\n";
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, _filePath, overwrite: true);
    }
}
