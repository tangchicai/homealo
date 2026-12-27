using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Homealo.Networking;

namespace ForzaTelemetry.Core;

public sealed record RecordOption(bool Enabled, string? Path);

public sealed class TelemetryServerOptions
{
    public int WebPort { get; init; } = 3000;
    public string WebHost { get; init; } = "0.0.0.0";
    public int[] UdpPorts { get; init; } = [5555, 5300];
    public IReadOnlyList<NetworkAdapterInfo>? UdpBindAdapters { get; init; }

    /// <summary>WebSocket broadcast rate cap in Hz. 0 = Unlimited (pass-through at game UDP rate); 10..240 = max Hz.</summary>
    public int TargetHz { get; init; }

    /// <summary>Built-in simulator rate in Hz (10..240, default 120).</summary>
    public int DemoHz { get; init; } = 120;
    public bool StartWithDemo { get; init; }
    public bool StartWithDualDemo { get; init; }
    public string InitialProfile { get; init; } = "auto";
    public bool AllowLanControl { get; init; }
    public RecordOption? Record { get; init; }
    public string? AppRoot { get; init; }
    public string? PublicDir { get; init; }
    public string? RecordingsDir { get; init; }
    public CarDatabase? CarDb { get; init; }
    public DriverRegistry? DriverRegistry { get; init; }
    public string? EnvDriverAliases { get; init; }
    public bool Quiet { get; init; }
    public long DriverOfflineTimeoutMs { get; init; } = 5000;
    public long DriverEvictionTimeoutMs { get; init; } = 300_000;
    public int DriverHousekeepingIntervalMs { get; init; } = 1000;
}

public static class CliOptions
{
    public static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                string next = args[i + 1];
                if (!string.IsNullOrEmpty(next) && !next.StartsWith("--", StringComparison.Ordinal))
                    return next;
                return null;
            }
        }
        return null;
    }

    public static bool HasFlag(string[] args, string flag)
    {
        foreach (string a in args)
        {
            if (string.Equals(a, flag, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static int[] ParseUdpPorts(string[] args, Func<string, string?> getEnv)
    {
        string? rawList = GetArg(args, "--udp-ports") ?? getEnv("UDP_PORTS");
        if (!string.IsNullOrWhiteSpace(rawList))
        {
            var ports = new List<int>();
            var seen = new HashSet<int>();
            foreach (string part in rawList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (int.TryParse(part, out int n) && n is > 0 and <= 65535 && seen.Add(n))
                    ports.Add(n);
            }
            if (ports.Count > 0)
                return [.. ports];
        }

        string? single = GetArg(args, "--udp-port") ?? getEnv("UDP_PORT");
        if (!string.IsNullOrWhiteSpace(single) && int.TryParse(single.Trim(), out int port) && port is > 0 and <= 65535)
            return [port];

        return [5555, 5300];
    }

    public static RecordOption? ParseRecordOption(string[] args, Func<string, string?> getEnv)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--record", StringComparison.Ordinal))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return new RecordOption(true, args[i + 1]);
                return new RecordOption(true, null);
            }
        }

        string? envVal = getEnv("RECORD_UDP")?.Trim();
        if (string.IsNullOrEmpty(envVal) || envVal == "0" || envVal.Equals("false", StringComparison.OrdinalIgnoreCase))
            return null;
        if (envVal == "1" || envVal.Equals("true", StringComparison.OrdinalIgnoreCase))
            return new RecordOption(true, null);
        return new RecordOption(true, envVal);
    }

    public static TelemetryServerOptions ParseServerOptions(string[] args, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        int webPort = 3000;
        string? rawPort = GetArg(args, "--port") ?? getEnv("WEB_PORT");
        if (!string.IsNullOrWhiteSpace(rawPort) && int.TryParse(rawPort, out int parsedPort) && parsedPort is >= 0 and <= 65535)
            webPort = parsedPort;

        int targetHz = 0;
        string? rawHz = GetArg(args, "--hz") ?? getEnv("TARGET_HZ");
        if (!string.IsNullOrWhiteSpace(rawHz) && int.TryParse(rawHz, out int parsedHz))
            targetHz = ForzaTelemetryEngine.NormalizeWsTargetHz(parsedHz);

        int demoHz = 120;
        string? rawDemoHz = GetArg(args, "--demo-hz") ?? getEnv("DEMO_HZ");
        if (!string.IsNullOrWhiteSpace(rawDemoHz) && int.TryParse(rawDemoHz, out int parsedDemoHz))
            demoHz = ForzaTelemetryEngine.NormalizeDemoHz(parsedDemoHz);

        bool demoDual = HasFlag(args, "--demo-dual") || getEnv("DEMO_DUAL") == "1";
        bool demo = demoDual || HasFlag(args, "--demo") || getEnv("DEMO") == "1";
        bool allowLan = HasFlag(args, "--allow-lan-control") || getEnv("ALLOW_LAN_CONTROL") == "1";
        string profile = ForzaParser.NormalizeGameProfile(GetArg(args, "--game") ?? getEnv("GAME_PROFILE") ?? "auto");
        string? root = GetArg(args, "--root") ?? getEnv("FH6_ROOT");

        return new TelemetryServerOptions
        {
            WebPort = webPort,
            UdpPorts = ParseUdpPorts(args, getEnv),
            TargetHz = targetHz,
            DemoHz = demoHz,
            StartWithDemo = demo,
            StartWithDualDemo = demoDual,
            InitialProfile = profile,
            AllowLanControl = allowLan,
            Record = ParseRecordOption(args, getEnv),
            AppRoot = root,
            EnvDriverAliases = getEnv("DRIVER_ALIASES")
        };
    }

    public static string ResolveAppRoot(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot) && Directory.Exists(explicitRoot))
            return Path.GetFullPath(explicitRoot);

        string cwd = Directory.GetCurrentDirectory();
        if (LooksLikeAppRoot(cwd))
            return cwd;

        string baseDir = AppContext.BaseDirectory;
        if (LooksLikeAppRoot(baseDir))
            return Path.GetFullPath(baseDir);

        foreach (string start in new[] { cwd, baseDir })
        {
            DirectoryInfo? dir = new(start);
            for (int depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
            {
                if (LooksLikeAppRoot(dir.FullName))
                    return dir.FullName;
            }
        }

        return cwd;
    }

    private static bool LooksLikeAppRoot(string dir) =>
        File.Exists(Path.Combine(dir, "data", "cars.json"));

    public static bool IsSameOrigin(string? hostHeader, string? originHeader)
    {
        if (string.IsNullOrWhiteSpace(originHeader))
            return true;
        if (string.IsNullOrWhiteSpace(hostHeader))
            return false;

        if (!Uri.TryCreate(originHeader, UriKind.Absolute, out Uri? originUri))
            return false;

        string originHost = originUri.IsDefaultPort
            ? originUri.Host
            : $"{originUri.Host}:{originUri.Port}";

        if (string.Equals(originHost, hostHeader, StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(originUri.Authority, hostHeader, StringComparison.OrdinalIgnoreCase);
    }

    public static string[] GetLanUrls(int port)
    {
        var urls = new List<string>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr.Address))
                        urls.Add($"http://{addr.Address}:{port}");
                }
            }
        }
        catch
        {
        }
        return [.. urls];
    }
}
