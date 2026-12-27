using System.Text;
using ForzaTelemetry.Core;
using Homealo.Core;
using Homealo.Networking;

namespace Homealo.Host.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        using var cts = new CancellationTokenSource();
        void OnCancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            Console.WriteLine("\n[homealo-host] shutting down...");
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        Console.CancelKeyPress += OnCancel;
        try
        {
            if (args.Length > 0)
            {
                string cmd = args[0].ToLowerInvariant();
                string[] rest = args.Length > 1 ? args[1..] : [];
                switch (cmd)
                {
                    case "sim":
                        return await SimRunner.RunCliAsync(rest, cts.Token);
                    case "replay":
                        return await ReplayRunner.RunCliAsync(rest, cts.Token);
                    case "dump":
                        return await DumpRunner.RunCliAsync(rest, cts.Token);
                    case "routes":
                        return await RunRoutesCommandAsync(rest, cts.Token);
                    case "help" or "--help" or "-h":
                        PrintHelp();
                        return 0;
                    case "serve":
                        return await RunHostAsync(rest, cts.Token);
                }
            }

            return await RunHostAsync(args, cts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
        }
    }

    private static async Task<int> RunHostAsync(string[] args, CancellationToken ct)
    {
        var paths = new AppPaths(CliOptions.GetArg(args, "--root"));
        var settingsStore = new SettingsStore(paths.SettingsPath);
        var db = new HomealoDatabase(paths.DatabasePath);
        db.EnsureBaseSchema();

        string? rawPort = CliOptions.GetArg(args, "--port");
        if (!string.IsNullOrWhiteSpace(rawPort) && int.TryParse(rawPort, out int port) && port is >= 0 and <= 65535)
            settingsStore.Current.Network.HostPort = port;

        int[] parsedUdpPorts = CliOptions.ParseUdpPorts(args, Environment.GetEnvironmentVariable);
        if (CliOptions.GetArg(args, "--udp-ports") is not null || CliOptions.GetArg(args, "--udp-port") is not null)
            settingsStore.Current.Network.ForzaUdpPorts = parsedUdpPorts;

        string? rawHz = CliOptions.GetArg(args, "--hz");
        if (!string.IsNullOrWhiteSpace(rawHz) && int.TryParse(rawHz, out int hz))
            settingsStore.Current.Forza.WsTargetHz = ForzaTelemetryEngine.NormalizeWsTargetHz(hz);

        string? rawGame = CliOptions.GetArg(args, "--game");
        if (!string.IsNullOrWhiteSpace(rawGame))
            settingsStore.Current.Forza.GameProfile = ForzaParser.NormalizeGameProfile(rawGame);

        if (CliOptions.HasFlag(args, "--allow-lan-control"))
            settingsStore.Current.Forza.AllowLanControl = true;

        bool startDemoDual = CliOptions.HasFlag(args, "--demo-dual");
        bool startDemo = startDemoDual || CliOptions.HasFlag(args, "--demo");

        using var coordinator = new NetworkCoordinator(
            new SystemNetworkAdapterProvider(),
            RouteServiceFactory.CreateDefault(),
            new ManagedRouteStore(paths.ManagedRoutesPath));

        await using var host = new Homealo.Host.Core.HomealoHostServer(paths, settingsStore, coordinator);
        EmbeddedHostStatus status = await host.StartAsync(ct);

        if (startDemo && host.ForzaEngine is { } engine)
            engine.SetDemoMode(true, startDemoDual);

        string wsRateText = settingsStore.Current.Forza.WsTargetHz == 0
            ? "unlimited"
            : $"{settingsStore.Current.Forza.WsTargetHz} Hz max";
        Console.WriteLine($"[homealo-host] Listening on port {status.HttpPort}:");
        foreach (string url in status.BoundUrls)
            Console.WriteLine($"  - {url}");
        Console.WriteLine($"[homealo-host] Forza UDP ports: {string.Join(", ", status.ActiveForzaUdpPorts)} (WS push: {wsRateText})");
        Console.WriteLine($"[homealo-host] Voice signaling: /ws/voice · UDP Relay port: {host.VoiceRelayUdpPort}");
        Console.WriteLine("[homealo-host] Video library: /api/video/library · HTTP Range stream: /media/stream/{id} · Sync: /ws/video");
        Console.WriteLine("[homealo-host] Games hub: /api/games/catalog · Authoritative Xiangqi WS: /ws/games/xiangqi");
        Console.WriteLine("[homealo-host] Press Ctrl+C to stop.");

        try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
        catch (OperationCanceledException) { }

        return 0;
    }

    private static async Task<int> RunRoutesCommandAsync(string[] args, CancellationToken ct)
    {
        var paths = new AppPaths();
        var settingsStore = new SettingsStore(paths.SettingsPath);
        using var coordinator = new NetworkCoordinator(
            new SystemNetworkAdapterProvider(),
            RouteServiceFactory.CreateDefault(),
            new ManagedRouteStore(paths.ManagedRoutesPath));

        string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "diagnose";
        NetworkDiagnosticsSnapshot snap = await coordinator.InspectAsync(settingsStore.Current.Network, ct);

        if (sub == "apply")
        {
            RouteApplyResult res = await coordinator.ApplyBypassPlanAsync(snap.BypassPlan, allowElevatedPrompt: false, ct);
            foreach (string msg in res.Messages) Console.WriteLine(msg);
            return res.Success ? 0 : 1;
        }

        if (sub == "cleanup")
        {
            RouteApplyResult res = await coordinator.CleanupBypassRoutesAsync(allowElevatedPrompt: false, ct);
            foreach (string msg in res.Messages) Console.WriteLine(msg);
            return res.Success ? 0 : 1;
        }

        Console.WriteLine("=== Adapters ===");
        foreach (NetworkAdapterInfo a in snap.Adapters)
            Console.WriteLine($"  [{a.KindBadge}] {a.Name} | {a.CidrText} | GW={a.DefaultGateway?.ToString() ?? "-"} | If#{a.InterfaceIndex} | Up={a.IsUp}");

        Console.WriteLine("\n=== Route Diagnoses ===");
        foreach (RouteDiagnosisResult d in snap.Diagnoses)
            Console.WriteLine($"  [{d.Status}] {d.TargetLabel} ({d.TargetIp}) -> {d.ActualInterfaceName} (GW {d.ActualNextHop}): {d.Detail}");

        Console.WriteLine("\n=== sing-box route_exclude_address ===");
        Console.WriteLine(snap.BypassPlan.SingBoxConfigSnippet);
        return 0;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Homealo Headless Host & Forza CLI (.NET 11)");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  homealo-host [serve] [--port 7080] [--hz 0|60..240] [--udp-ports 5555,5300] [--demo|--demo-dual] [--allow-lan-control]");
        Console.WriteLine("  homealo-host routes [diagnose|apply|cleanup]        Inspect or apply sing-box/WG bypass routes");
        Console.WriteLine("  homealo-host sim [--dual] [options]                 Run Forza UDP simulator");
        Console.WriteLine("  homealo-host replay <file.fudp> [options]           Replay recorded .fudp capture");
        Console.WriteLine("  homealo-host dump [--port 5555]                     Capture & inspect raw Forza UDP packets");
    }
}
