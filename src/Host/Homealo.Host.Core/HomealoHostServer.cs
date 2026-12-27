using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForzaTelemetry.Core;
using Homealo.Clipboard;
using Homealo.Core;
using Homealo.Networking;
using Homealo.Video;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Homealo.Host.Core;

public sealed record HostHealthDto(
    string Service,
    string Version,
    string DeviceName,
    int HttpPort,
    string[] BoundUrls,
    int[] ForzaUdpPorts,
    int VoiceRelayUdpPort,
    bool HasProxyTunActive,
    bool AnyRouteHijacked);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostHealthDto))]
internal sealed partial class HostCoreJsonContext : JsonSerializerContext;

/// <summary>
/// Unified Homealo embedded / standalone Kestrel Host.
/// Binds strictly to user-selected local IPv4 adapters (never sing-box ProxyTun) and mounts module endpoints.
/// </summary>
public sealed class HomealoHostServer : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private readonly SettingsStore _settingsStore;
    private readonly NetworkCoordinator _networkCoordinator;
    private readonly ForzaTelemetryEngine? _sharedForzaEngine;
    private readonly ClipboardService? _sharedClipboardService;
    private readonly VideoLibraryService? _sharedVideoService;

    private ForzaTelemetryEngine? _ownedForzaEngine;
    private HomealoDatabase? _ownedDatabase;
    private ClipboardService? _ownedClipboardService;
    private VideoLibraryService? _ownedVideoService;
    private ForzaWebAdapter? _forzaAdapter;
    private ClipboardWebAdapter? _clipboardAdapter;
    private VoiceWebAdapter? _voiceAdapter;
    private VideoWebAdapter? _videoAdapter;
    private GamesWebAdapter? _gamesAdapter;
    private WebApplication? _app;
    private int _httpPort;
    private string[] _boundUrls = [];
    private bool _disposed;

    public bool IsRunning => _app is not null;
    public int HttpPort => _httpPort;
    public string[] BoundUrls => [.. _boundUrls];
    public ForzaTelemetryEngine? ForzaEngine => _sharedForzaEngine ?? _ownedForzaEngine;
    public ClipboardService? Clipboard => _sharedClipboardService ?? _ownedClipboardService;
    public VideoLibraryService? VideoLibrary => _sharedVideoService ?? _ownedVideoService;
    public int VoiceRelayUdpPort => _voiceAdapter?.RelayUdpPort ?? 0;

    public HomealoHostServer(
        AppPaths paths,
        SettingsStore settingsStore,
        NetworkCoordinator networkCoordinator,
        ForzaTelemetryEngine? sharedForzaEngine = null,
        ClipboardService? sharedClipboardService = null,
        VideoLibraryService? sharedVideoService = null)
    {
        _paths = paths;
        _settingsStore = settingsStore;
        _networkCoordinator = networkCoordinator;
        _sharedForzaEngine = sharedForzaEngine;
        _sharedClipboardService = sharedClipboardService;
        _sharedVideoService = sharedVideoService;
    }

    public async Task<EmbeddedHostStatus> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_app is not null)
            return GetStatus();

        HomealoSettings settings = _settingsStore.Current;
        NetworkDiagnosticsSnapshot netDiag = await _networkCoordinator.InspectAsync(settings.Network, cancellationToken);
        List<NetworkAdapterInfo> bindAdapters = NetworkAdapterClassifier.ResolveBindTargets(netDiag.Adapters, settings.Network, includeLoopback: true);

        if (bindAdapters.Count == 0)
        {
            bindAdapters.Add(new NetworkAdapterInfo(
                "loopback", "Loopback", "Fallback Loopback", NetworkAdapterKind.Loopback,
                false, true, false, 1, IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), null, null,
                System.Net.NetworkInformation.NetworkInterfaceType.Loopback));
        }

        ForzaTelemetryEngine engine = _sharedForzaEngine ?? (_ownedForzaEngine = new ForzaTelemetryEngine(new TelemetryServerOptions
        {
            WebPort = settings.Network.HostPort,
            UdpPorts = settings.Network.ForzaUdpPorts,
            TargetHz = settings.Forza.WsTargetHz,
            DemoHz = settings.Forza.DemoHz,
            InitialProfile = settings.Forza.GameProfile,
            AllowLanControl = settings.Forza.AllowLanControl,
            AppRoot = _paths.AppRoot,
            RecordingsDir = _paths.RecordingsDirectory,
            CarDb = new CarDatabase(_paths.BuiltinCarsPath, _paths.CustomCarsPath),
            DriverRegistry = new DriverRegistry(_paths.DriversPath),
            Quiet = true
        }));

        engine.ResolveWebPort = () => _httpPort;
        if (!engine.IsStarted)
            engine.StartUdp(bindAdapters, cancellationToken);

        _forzaAdapter = new ForzaWebAdapter(engine, settings.Forza.AllowLanControl);

        ClipboardService clipboardService;
        if (_sharedClipboardService is not null)
        {
            clipboardService = _sharedClipboardService;
        }
        else
        {
            _ownedDatabase ??= new HomealoDatabase(_paths.DatabasePath);
            clipboardService = _ownedClipboardService = new ClipboardService(new ClipboardRepository(_ownedDatabase));
        }
        _clipboardAdapter = new ClipboardWebAdapter(clipboardService);

        VideoLibraryService videoService;
        if (_sharedVideoService is not null)
        {
            videoService = _sharedVideoService;
        }
        else
        {
            _ownedDatabase ??= new HomealoDatabase(_paths.DatabasePath);
            var headlessLauncher = new DesktopMpvLauncher(() => _settingsStore.Current.Video.MpvPath);
            videoService = _ownedVideoService = new VideoLibraryService(
                _paths,
                _settingsStore,
                new VideoLibraryRepository(_ownedDatabase),
                new ExternalMpvPlayerAdapter(headlessLauncher));
        }
        _videoAdapter = new VideoWebAdapter(videoService);
        _gamesAdapter = new GamesWebAdapter();
        _voiceAdapter = new VoiceWebAdapter();
        try
        {
            _voiceAdapter.StartRelay(bindAdapters, settings.Network.VoiceUdpPort, cancellationToken);
        }
        catch
        {
            // Fallback to ephemeral port if default VoiceUdpPort is busy
            _voiceAdapter.StartRelay(bindAdapters, 0, cancellationToken);
        }

        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.Services.AddRoutingCore();

        var listenIps = new HashSet<IPAddress>();
        foreach (NetworkAdapterInfo a in bindAdapters)
            listenIps.Add(a.IPv4Address);
        listenIps.Add(IPAddress.Loopback);

        int requestedPort = settings.Network.HostPort;
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            foreach (IPAddress ip in listenIps)
                kestrel.Listen(ip, requestedPort);
        });

        WebApplication app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

        app.MapGet("/api/health", async context =>
        {
            NetworkDiagnosticsSnapshot liveDiag = await _networkCoordinator.InspectAsync(_settingsStore.Current.Network, context.RequestAborted);
            var health = new HostHealthDto(
                "Homealo.Host",
                "0.5.0-phase5",
                _settingsStore.Current.DeviceName,
                _httpPort,
                _boundUrls,
                engine.ActiveUdpPorts,
                _voiceAdapter?.RelayUdpPort ?? 0,
                liveDiag.HasProxyTunActive,
                liveDiag.AnyHijackedByProxyTun);
            context.Response.ContentType = "application/json; charset=utf-8";
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(health, HostCoreJsonContext.Default.HostHealthDto);
            await context.Response.Body.WriteAsync(payload, context.RequestAborted);
        });

        _forzaAdapter.MapEndpoints(app);
        _clipboardAdapter.MapEndpoints(app);
        _voiceAdapter.MapEndpoints(app);
        _videoAdapter.MapEndpoints(app);
        _gamesAdapter.MapEndpoints(app);

        await app.StartAsync(cancellationToken);
        _app = app;

        var urls = new List<string>();
        IServerAddressesFeature? addrFeature = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        if (addrFeature is not null)
        {
            foreach (string addr in addrFeature.Addresses)
            {
                urls.Add(addr);
                if (Uri.TryCreate(addr, UriKind.Absolute, out Uri? uri) && uri.Port > 0)
                    _httpPort = uri.Port;
            }
        }
        _boundUrls = [.. urls];

        return GetStatus();
    }

    public async Task<EmbeddedHostStatus> StopAsync()
    {
        if (_voiceAdapter is not null)
        {
            await _voiceAdapter.DisposeAsync();
            _voiceAdapter = null;
        }

        if (_gamesAdapter is not null)
        {
            await _gamesAdapter.DisposeAsync();
            _gamesAdapter = null;
        }

        if (_videoAdapter is not null)
        {
            await _videoAdapter.DisposeAsync();
            _videoAdapter = null;
        }

        if (_ownedVideoService is not null)
        {
            await _ownedVideoService.DisposeAsync();
            _ownedVideoService = null;
        }

        if (_clipboardAdapter is not null)
        {
            await _clipboardAdapter.DisposeAsync();
            _clipboardAdapter = null;
        }

        if (_ownedClipboardService is not null)
        {
            await _ownedClipboardService.DisposeAsync();
            _ownedClipboardService = null;
        }

        if (_ownedDatabase is not null)
        {
            _ownedDatabase.ClearConnectionPool();
            _ownedDatabase = null;
        }

        if (_forzaAdapter is not null)
        {
            await _forzaAdapter.DisposeAsync();
            _forzaAdapter = null;
        }

        if (_ownedForzaEngine is not null)
        {
            await _ownedForzaEngine.DisposeAsync();
            _ownedForzaEngine = null;
        }

        if (_app is not null)
        {
            try { await _app.StopAsync(CancellationToken.None); } catch { }
            await _app.DisposeAsync();
            _app = null;
        }

        _httpPort = 0;
        _boundUrls = [];
        return GetStatus();
    }

    public EmbeddedHostStatus GetStatus(string? lastError = null) => new(
        IsRunning: _app is not null,
        HttpPort: _httpPort,
        BoundUrls: [.. _boundUrls],
        ActiveForzaUdpPorts: ForzaEngine?.ActiveUdpPorts ?? [],
        LastError: lastError);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync();
    }
}

public sealed class DesktopEmbeddedHostController : IEmbeddedHostController, IAsyncDisposable
{
    private readonly HomealoHostServer _server;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _lastError;

    public bool IsSupported => true;
    public event Action<EmbeddedHostStatus>? StatusChanged;

    public DesktopEmbeddedHostController(HomealoHostServer server)
    {
        _server = server;
    }

    public EmbeddedHostStatus GetStatus() => _server.GetStatus(_lastError);

    public async Task<EmbeddedHostStatus> StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _lastError = null;
            EmbeddedHostStatus status = await _server.StartAsync(cancellationToken);
            StatusChanged?.Invoke(status);
            return status;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            EmbeddedHostStatus err = _server.GetStatus(_lastError);
            StatusChanged?.Invoke(err);
            return err;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<EmbeddedHostStatus> StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _lastError = null;
            EmbeddedHostStatus status = await _server.StopAsync();
            StatusChanged?.Invoke(status);
            return status;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _gate.Dispose();
    }
}
