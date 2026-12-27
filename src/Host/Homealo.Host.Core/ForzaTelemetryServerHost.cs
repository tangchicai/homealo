using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using ForzaTelemetry.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace Homealo.Host.Core;

public sealed record StartedServerInfo(int WebPort, int[] UdpPorts);

/// <summary>
/// WebSocket + HTTP API adapter for ForzaTelemetryEngine (100% protocol compatible with legacy fh6-server.exe).
/// Can run standalone via TelemetryServerHost or mounted into the unified HomealoHostServer.
/// </summary>
public sealed class ForzaWebAdapter : IAsyncDisposable
{
    public const string ControlDeniedMessage = "仅本机可修改服务器设置（启动时加 --allow-lan-control 可放开局域网控制）";

    private sealed class WsClient(long id, WebSocket socket, bool canControl)
    {
        private readonly Lock _subLock = new();
        private readonly HashSet<string> _subscribedDrivers = new(StringComparer.OrdinalIgnoreCase);

        public long Id { get; } = id;
        public bool CanControl { get; } = canControl;
        public WebSocket Socket { get; } = socket;
        public bool AutoFollow { get; private set; } = true;

        public Channel<ReadOnlyMemory<byte>> ControlChannel { get; } = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

        public Channel<ReadOnlyMemory<byte>> TelemetryChannel { get; } = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(96) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });

        public void SetSubscription(string[]? drivers)
        {
            lock (_subLock)
            {
                _subscribedDrivers.Clear();
                if (drivers is null || drivers.Length == 0)
                {
                    AutoFollow = true;
                    return;
                }

                AutoFollow = false;
                foreach (string raw in drivers)
                {
                    if (!string.IsNullOrWhiteSpace(raw))
                        _subscribedDrivers.Add(DriverRegistry.NormalizeDriverId(raw));
                }
                if (_subscribedDrivers.Count == 0)
                    AutoFollow = true;
            }
        }

        public bool MatchesDriver(string driverId, string? primaryDriverId)
        {
            lock (_subLock)
            {
                if (AutoFollow)
                    return string.Equals(driverId, primaryDriverId, StringComparison.OrdinalIgnoreCase);
                return _subscribedDrivers.Contains(driverId);
            }
        }

        public List<string> GetSubscribedDriverSnapshot(string? primaryDriverId)
        {
            lock (_subLock)
            {
                if (AutoFollow)
                    return primaryDriverId is not null ? [primaryDriverId] : [];
                return [.. _subscribedDrivers];
            }
        }

        public void EnqueueControl(ReadOnlyMemory<byte> utf8Json) => ControlChannel.Writer.TryWrite(utf8Json);
        public void EnqueueTelemetry(ReadOnlyMemory<byte> utf8Json) => TelemetryChannel.Writer.TryWrite(utf8Json);
        public void CompleteChannels()
        {
            ControlChannel.Writer.TryComplete();
            TelemetryChannel.Writer.TryComplete();
        }
    }

    private readonly ForzaTelemetryEngine _engine;
    private readonly bool _allowLanControl;
    private readonly ConcurrentDictionary<long, WsClient> _clients = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private long _nextClientId;
    private bool _disposed;

    public int ConnectedClientCount => _clients.Count;

    public ForzaWebAdapter(ForzaTelemetryEngine engine, bool allowLanControl)
    {
        _engine = engine;
        _allowLanControl = allowLanControl;

        _engine.HasActiveConsumers = () => !_clients.IsEmpty;
        _engine.TelemetryEmitted += OnEngineTelemetry;
        _engine.DriversListChanged += OnEngineDriversChanged;
        _engine.ServerInfoChanged += OnEngineServerInfoChanged;
        _engine.CarUpdated += OnEngineCarUpdated;
        _engine.CaptureStateChanged += OnEngineCaptureChanged;
    }

    private bool CanControl(IPAddress? remoteIp) =>
        _allowLanControl || DriverRegistry.IsLoopbackAddress(remoteIp);

    public void MapEndpoints(WebApplication app, string? staticPublicDir = null)
    {
        if (!string.IsNullOrWhiteSpace(staticPublicDir) && Directory.Exists(staticPublicDir))
        {
            var provider = new PhysicalFileProvider(Path.GetFullPath(staticPublicDir));
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });
        }

        app.Map("/ws", HandleWebSocketAsync);
        app.Map("/ws/forza", HandleWebSocketAsync);

        app.Use(async (context, next) =>
        {
            PathString path = context.Request.Path;
            bool isForzaWriteApi =
                (path.StartsWithSegments("/api/demo", StringComparison.OrdinalIgnoreCase) ||
                 path.StartsWithSegments("/api/profile", StringComparison.OrdinalIgnoreCase) ||
                 path.StartsWithSegments("/api/hz", StringComparison.OrdinalIgnoreCase) ||
                 path.StartsWithSegments("/api/capture", StringComparison.OrdinalIgnoreCase) ||
                 path.StartsWithSegments("/api/cars", StringComparison.OrdinalIgnoreCase) ||
                 path.StartsWithSegments("/api/drivers", StringComparison.OrdinalIgnoreCase)) &&
                !HttpMethods.IsGet(context.Request.Method) &&
                !HttpMethods.IsHead(context.Request.Method);

            if (isForzaWriteApi)
            {
                bool sameOrigin = CliOptions.IsSameOrigin(context.Request.Headers.Host.ToString(), context.Request.Headers.Origin.ToString());
                if (!sameOrigin || !CanControl(context.Connection.RemoteIpAddress))
                {
                    await WriteJsonAsync(context, new ErrorResponseDto(false, ControlDeniedMessage), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status403Forbidden);
                    return;
                }
            }
            await next();
        });

        app.MapGet("/api/status", async context =>
        {
            ServerInfoDto info = _engine.GetServerInfo();
            var status = new ApiStatusDto(
                info.UdpPort, info.UdpPorts, info.WebPort, info.TargetHz, info.UdpHz, info.UdpActive,
                info.LastUdpPort, info.LastFormat, info.LastDetectedGame, info.GameProfile, info.AvailableProfiles,
                info.DemoActive, info.DemoDual, info.LanControl, info.Capture, info.CarDb, info.LanUrls,
                info.DriverCount, info.OnlineDriverCount, info.PrimaryDriverId,
                _clients.Count, _engine.UdpPacketsTotal, _engine.LastSource);
            await WriteJsonAsync(context, status, TelemetryJsonContext.Default.ApiStatusDto);
        });

        app.MapPost("/api/demo", async context =>
        {
            DemoRequestDto? req = await ReadJsonAsync(context, TelemetryJsonContext.Default.DemoRequestDto);
            bool desiredEnabled = req?.Enabled ?? !_engine.DemoActive;
            bool desiredDual = req?.Dual ?? (desiredEnabled && _engine.DemoDual);
            (bool active, bool dual) = _engine.SetDemoMode(desiredEnabled, desiredDual);
            await WriteJsonAsync(context, new DemoResponseDto(active, dual), TelemetryJsonContext.Default.DemoResponseDto);
        });

        app.MapPost("/api/profile", async context =>
        {
            ProfileRequestDto? req = await ReadJsonAsync(context, TelemetryJsonContext.Default.ProfileRequestDto);
            string next = _engine.SetGameProfile(req?.Profile);
            await WriteJsonAsync(context, new ProfileResponseDto(next), TelemetryJsonContext.Default.ProfileResponseDto);
        });

        app.MapPost("/api/hz", async context =>
        {
            WsHzRequestDto? req = await ReadJsonAsync(context, TelemetryJsonContext.Default.WsHzRequestDto);
            int next = _engine.SetWsTargetHz(req?.TargetHz ?? 0);
            await WriteJsonAsync(context, new WsHzResponseDto(next), TelemetryJsonContext.Default.WsHzResponseDto);
        });

        app.MapGet("/api/capture/status", async context =>
        {
            await WriteJsonAsync(context, new CaptureStatusResponseDto(true, _engine.GetCaptureStatus()), TelemetryJsonContext.Default.CaptureStatusResponseDto);
        });

        app.MapPost("/api/capture/start", async context =>
        {
            try
            {
                CaptureStartRequestDto? req = await ReadJsonAsync(context, TelemetryJsonContext.Default.CaptureStartRequestDto);
                string target = UdpRecorder.SanitizeCaptureName(req?.Name, _engine.RecordingsDir);
                CaptureStatusDto capture = _engine.StartCapture(target);
                await WriteJsonAsync(context, new CaptureStatusResponseDto(true, capture), TelemetryJsonContext.Default.CaptureStatusResponseDto);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, new ErrorResponseDto(false, ex.Message), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status500InternalServerError);
            }
        });

        app.MapPost("/api/capture/stop", async context =>
        {
            try
            {
                CaptureStatusDto capture = _engine.StopCapture();
                await WriteJsonAsync(context, new CaptureStatusResponseDto(true, capture), TelemetryJsonContext.Default.CaptureStatusResponseDto);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, new ErrorResponseDto(false, ex.Message), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status500InternalServerError);
            }
        });

        app.MapGet("/api/cars/stats", async context =>
        {
            CarDbStatsDto s = _engine.CarDb.GetStats();
            await WriteJsonAsync(context, new CarStatsResponseDto(s.BuiltinCount, s.CustomCount, s.TotalCount, _engine.CarDb.GetAllCustom()), TelemetryJsonContext.Default.CarStatsResponseDto);
        });

        app.MapGet("/api/cars/{ordinal}", async (HttpContext context, string ordinal) =>
        {
            if (!int.TryParse(ordinal, out int id))
            {
                await WriteJsonAsync(context, new ErrorResponseDto(false, "Invalid ordinal"), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status400BadRequest);
                return;
            }
            CarInfoDto? info = _engine.CarDb.Lookup(id);
            await WriteJsonAsync(context, new CarLookupResponseDto(id, info), TelemetryJsonContext.Default.CarLookupResponseDto);
        });

        app.MapPost("/api/cars/custom", async context =>
        {
            try
            {
                CarCustomRequestDto? req = await ReadJsonAsync(context, TelemetryJsonContext.Default.CarCustomRequestDto);
                if (req is null)
                {
                    await WriteJsonAsync(context, new ErrorResponseDto(false, "Invalid request body"), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status400BadRequest);
                    return;
                }
                CarInfoDto info = _engine.SetCustomCar(req.Ordinal, req.Name);
                await WriteJsonAsync(context, new CarMutationResponseDto(true, info, _engine.CarDb.GetStats()), TelemetryJsonContext.Default.CarMutationResponseDto);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, new ErrorResponseDto(false, ex.Message), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status400BadRequest);
            }
        });

        app.MapDelete("/api/cars/custom/{ordinal}", async (HttpContext context, string ordinal) =>
        {
            if (!int.TryParse(ordinal, out int id))
            {
                await WriteJsonAsync(context, new ErrorResponseDto(false, "Invalid ordinal"), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status400BadRequest);
                return;
            }
            CarInfoDto? info = _engine.RemoveCustomCar(id);
            await WriteJsonAsync(context, new CarMutationResponseDto(true, info, _engine.CarDb.GetStats()), TelemetryJsonContext.Default.CarMutationResponseDto);
        });

        app.MapGet("/api/drivers", async context =>
        {
            DriversListEventDto list = _engine.GetDriversList();
            await WriteJsonAsync(context, new DriversApiResponseDto(true, list.Drivers, list.PrimaryDriverId, list.Aliases), TelemetryJsonContext.Default.DriversApiResponseDto);
        });

        app.MapPost("/api/drivers/alias", async context =>
        {
            try
            {
                DriverAliasRequestDto? req = await ReadJsonAsync(context, TelemetryJsonContext.Default.DriverAliasRequestDto);
                if (req is null)
                {
                    await WriteJsonAsync(context, new ErrorResponseDto(false, "Invalid request body"), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status400BadRequest);
                    return;
                }
                (string id, string name, bool hasCustom) = _engine.SetDriverAlias(req.Id, req.Name);
                await WriteJsonAsync(context, new DriverAliasResponseDto(true, id, name, hasCustom, _engine.Drivers.GetAllAliases()), TelemetryJsonContext.Default.DriverAliasResponseDto);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(context, new ErrorResponseDto(false, ex.Message), TelemetryJsonContext.Default.ErrorResponseDto, StatusCodes.Status400BadRequest);
            }
        });

        app.MapDelete("/api/drivers/alias/{*id}", async (HttpContext context, string id) =>
        {
            string decoded = Uri.UnescapeDataString(id);
            (string normId, string name, bool hasCustom) = _engine.RemoveDriverAlias(decoded);
            await WriteJsonAsync(context, new DriverAliasResponseDto(true, normId, name, hasCustom, _engine.Drivers.GetAllAliases()), TelemetryJsonContext.Default.DriverAliasResponseDto);
        });
    }

    private async Task HandleWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!CliOptions.IsSameOrigin(context.Request.Headers.Host.ToString(), context.Request.Headers.Origin.ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync();
        long clientId = Interlocked.Increment(ref _nextClientId);
        bool canControl = CanControl(context.Connection.RemoteIpAddress);
        var client = new WsClient(clientId, ws, canControl);
        _clients[clientId] = client;

        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _shutdownCts.Token);

        client.EnqueueControl(SerializeMessage("server:info", _engine.GetServerInfo(), TelemetryJsonContext.Default.WsOutboundMessageServerInfoDto));
        client.EnqueueControl(SerializeMessage("drivers:list", _engine.GetDriversList(), TelemetryJsonContext.Default.WsOutboundMessageDriversListEventDto));
        SendLatestSnapshotsToClient(client);

        Task writerTask = RunWsWriterLoopAsync(client, connCts.Token);
        try
        {
            await RunWsReaderLoopAsync(client, connCts.Token);
        }
        finally
        {
            _clients.TryRemove(clientId, out _);
            client.CompleteChannels();
            await connCts.CancelAsync();
            try { await writerTask; } catch { }
        }
    }

    private void SendLatestSnapshotsToClient(WsClient client)
    {
        string? primary = _engine.ResolvePrimaryDriverId(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        foreach (string driverId in client.GetSubscribedDriverSnapshot(primary))
        {
            if (_engine.GetDriverLatestPayload(driverId) is { } latest)
                client.EnqueueTelemetry(SerializeMessage("telemetry", latest, TelemetryJsonContext.Default.WsOutboundMessageTelemetryPayloadDto));
        }
    }

    private static async Task RunWsWriterLoopAsync(WsClient client, CancellationToken ct)
    {
        ChannelReader<ReadOnlyMemory<byte>> ctrl = client.ControlChannel.Reader;
        ChannelReader<ReadOnlyMemory<byte>> tele = client.TelemetryChannel.Reader;

        try
        {
            while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
            {
                while (ctrl.TryRead(out ReadOnlyMemory<byte> ctrlMsg))
                    await client.Socket.SendAsync(ctrlMsg, WebSocketMessageType.Text, endOfMessage: true, ct);

                if (tele.TryRead(out ReadOnlyMemory<byte> teleMsg))
                {
                    await client.Socket.SendAsync(teleMsg, WebSocketMessageType.Text, endOfMessage: true, ct);
                    continue;
                }

                Task<bool> waitCtrl = ctrl.WaitToReadAsync(ct).AsTask();
                Task<bool> waitTele = tele.WaitToReadAsync(ct).AsTask();
                Task completed = await Task.WhenAny(waitCtrl, waitTele);
                if (completed == waitCtrl && !await waitCtrl && tele.Completion.IsCompleted)
                    break;
                if (completed == waitTele && !await waitTele && ctrl.Completion.IsCompleted)
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RunWsReaderLoopAsync(WsClient client, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var ms = new MemoryStream();
            while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
            {
                ValueWebSocketReceiveResult result = await client.Socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try { await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); }
                    catch { }
                    break;
                }

                if (result.MessageType != WebSocketMessageType.Text)
                    continue;

                if (ms.Length + result.Count > 16384)
                {
                    ms.SetLength(0);
                    continue;
                }

                ms.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                    continue;

                HandleWsInboundText(client, ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
                ms.SetLength(0);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void HandleWsInboundText(WsClient client, ReadOnlySpan<byte> utf8)
    {
        WsInboundMessage? msg;
        try { msg = JsonSerializer.Deserialize(utf8, TelemetryJsonContext.Default.WsInboundMessage); }
        catch { return; }

        if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
            return;

        switch (msg.Type)
        {
            case "subscribe":
                client.SetSubscription(msg.Drivers);
                SendLatestSnapshotsToClient(client);
                break;

            case "demo:toggle":
                if (!client.CanControl) { SendControlDenied(client, "demo:toggle"); return; }
                bool nextEnabled = msg.Enabled ?? !_engine.DemoActive;
                bool nextDual = msg.Dual ?? (nextEnabled && _engine.DemoDual);
                _engine.SetDemoMode(nextEnabled, nextDual);
                break;

            case "game:profile":
                if (!client.CanControl) { SendControlDenied(client, "game:profile"); return; }
                _engine.SetGameProfile(msg.Profile);
                break;

            case "ws:hz":
                if (!client.CanControl) { SendControlDenied(client, "ws:hz"); return; }
                _engine.SetWsTargetHz(msg.TargetHz ?? 0);
                break;

            case "capture:toggle":
                if (!client.CanControl) { SendControlDenied(client, "capture:toggle"); return; }
                bool shouldStart = msg.Enabled ?? !_engine.GetCaptureStatus().Active;
                try
                {
                    if (shouldStart) _engine.StartCapture();
                    else _engine.StopCapture();
                }
                catch (Exception ex)
                {
                    client.EnqueueControl(SerializeMessage("control:denied", new ControlDeniedDto("capture:toggle", $"录制失败: {ex.Message}"), TelemetryJsonContext.Default.WsOutboundMessageControlDeniedDto));
                }
                break;
        }
    }

    private void SendControlDenied(WsClient client, string action)
    {
        client.EnqueueControl(SerializeMessage("control:denied", new ControlDeniedDto(action, ControlDeniedMessage), TelemetryJsonContext.Default.WsOutboundMessageControlDeniedDto));
        client.EnqueueControl(SerializeMessage("server:info", _engine.GetServerInfo(), TelemetryJsonContext.Default.WsOutboundMessageServerInfoDto));
    }

    private void OnEngineTelemetry(string driverId, TelemetryPayloadDto payload, long nowMs)
    {
        if (_disposed || _clients.IsEmpty)
            return;

        string? primary = _engine.ResolvePrimaryDriverId(nowMs);
        ReadOnlyMemory<byte> serialized = default;

        foreach (WsClient client in _clients.Values)
        {
            if (!client.MatchesDriver(driverId, primary))
                continue;

            if (serialized.IsEmpty)
                serialized = SerializeMessage("telemetry", payload, TelemetryJsonContext.Default.WsOutboundMessageTelemetryPayloadDto);

            client.EnqueueTelemetry(serialized);
        }
    }

    private void OnEngineDriversChanged(DriversListEventDto list) =>
        BroadcastControl("drivers:list", list, TelemetryJsonContext.Default.WsOutboundMessageDriversListEventDto);

    private void OnEngineServerInfoChanged(ServerInfoDto info) =>
        BroadcastControl("server:info", info, TelemetryJsonContext.Default.WsOutboundMessageServerInfoDto);

    private void OnEngineCarUpdated(CarUpdatedEventDto evt) =>
        BroadcastControl("car:updated", evt, TelemetryJsonContext.Default.WsOutboundMessageCarUpdatedEventDto);

    private void OnEngineCaptureChanged(bool started, CaptureStatusDto status) =>
        BroadcastControl(started ? "capture:started" : "capture:stopped", status, TelemetryJsonContext.Default.WsOutboundMessageCaptureStatusDto);

    private void BroadcastControl<T>(string type, T data, JsonTypeInfo<WsOutboundMessage<T>> typeInfo)
    {
        if (_disposed || _clients.IsEmpty) return;
        ReadOnlyMemory<byte> bytes = SerializeMessage(type, data, typeInfo);
        foreach (WsClient client in _clients.Values)
            client.EnqueueControl(bytes);
    }

    private static ReadOnlyMemory<byte> SerializeMessage<T>(string type, T data, JsonTypeInfo<WsOutboundMessage<T>> typeInfo) =>
        JsonSerializer.SerializeToUtf8Bytes(new WsOutboundMessage<T>(type, data), typeInfo);

    private static async Task WriteJsonAsync<T>(HttpContext context, T value, JsonTypeInfo<T> typeInfo, int statusCode = StatusCodes.Status200OK)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        await context.Response.Body.WriteAsync(bytes);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpContext context, JsonTypeInfo<T> typeInfo)
    {
        if (context.Request.ContentLength is 0)
            return default;
        try { return await JsonSerializer.DeserializeAsync(context.Request.Body, typeInfo, context.RequestAborted); }
        catch (JsonException) { return default; }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _engine.TelemetryEmitted -= OnEngineTelemetry;
        _engine.DriversListChanged -= OnEngineDriversChanged;
        _engine.ServerInfoChanged -= OnEngineServerInfoChanged;
        _engine.CarUpdated -= OnEngineCarUpdated;
        _engine.CaptureStateChanged -= OnEngineCaptureChanged;
        _engine.HasActiveConsumers = null;

        await _shutdownCts.CancelAsync();
        foreach (WsClient client in _clients.Values)
            client.CompleteChannels();
        _clients.Clear();
        _shutdownCts.Dispose();
    }
}

/// <summary>
/// Standalone backward-compatible Forza telemetry server host wrapping ForzaTelemetryEngine + ForzaWebAdapter.
/// </summary>
public sealed class TelemetryServerHost : IAsyncDisposable
{
    private readonly TelemetryServerOptions _options;
    private readonly ForzaTelemetryEngine _engine;
    private readonly ForzaWebAdapter _webAdapter;
    private WebApplication? _app;
    private int _webPort;
    private bool _disposed;

    public int WebPort => _webPort;
    public int[] ActiveUdpPorts => _engine.ActiveUdpPorts;
    public long UdpPacketsTotal => _engine.UdpPacketsTotal;
    public bool DemoActive => _engine.DemoActive;
    public bool DemoDual => _engine.DemoDual;
    public string GameProfile => _engine.GameProfile;
    public CarDatabase CarDb => _engine.CarDb;
    public DriverRegistry Drivers => _engine.Drivers;
    public TelemetryPayloadDto? LatestPayload => _engine.LatestPayload;

    public TelemetryPayloadDto? GetDriverLatestPayload(string driverId) => _engine.GetDriverLatestPayload(driverId);
    public DriversListEventDto GetDriversList(long? nowOverrideMs = null) => _engine.GetDriversList(nowOverrideMs);
    internal void HandleUdpDatagram(ReadOnlySpan<byte> msg, string rawSourceIp, int sourcePort, int listenPort, long? nowOverrideMs = null) =>
        _engine.HandleUdpDatagram(msg, rawSourceIp, sourcePort, listenPort, nowOverrideMs);
    internal void RunHousekeepingNow(long? nowOverrideMs = null) => _engine.RunHousekeepingNow(nowOverrideMs);

    public TelemetryServerHost(TelemetryServerOptions? options = null)
    {
        _options = options ?? new TelemetryServerOptions();
        _webPort = _options.WebPort;
        _engine = new ForzaTelemetryEngine(_options) { ResolveWebPort = () => _webPort };
        _webAdapter = new ForzaWebAdapter(_engine, _options.AllowLanControl);
    }

    public async Task<StartedServerInfo> StartAsync(CancellationToken cancellationToken = default)
    {
        int[] udpPorts = _engine.StartUdp(_options.UdpBindAdapters, cancellationToken);

        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.Services.AddRoutingCore();

        IPAddress bindIp = string.Equals(_options.WebHost, "0.0.0.0", StringComparison.Ordinal)
            ? IPAddress.Any
            : IPAddress.TryParse(_options.WebHost, out IPAddress? parsed)
                ? parsed
                : IPAddress.Any;

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(bindIp, _options.WebPort));

        WebApplication app = builder.Build();
        _app = app;
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

        string appRoot = CliOptions.ResolveAppRoot(_options.AppRoot);
        string publicDir = _options.PublicDir ?? Path.Combine(appRoot, "public");
        _webAdapter.MapEndpoints(app, publicDir);

        await app.StartAsync(cancellationToken);

        IServerAddressesFeature? addrFeature = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        if (addrFeature is not null)
        {
            foreach (string address in addrFeature.Addresses)
            {
                if (Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && uri.Port > 0)
                {
                    _webPort = uri.Port;
                    break;
                }
            }
        }

        return new StartedServerInfo(_webPort, udpPorts);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _webAdapter.DisposeAsync();
        await _engine.DisposeAsync();

        if (_app is not null)
        {
            try { await _app.StopAsync(CancellationToken.None); } catch { }
            await _app.DisposeAsync();
            _app = null;
        }
    }
}
