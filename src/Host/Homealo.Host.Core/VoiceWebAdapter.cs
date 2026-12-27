using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Homealo.Networking;
using Homealo.Voice;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Homealo.Host.Core;

/// <summary>
/// ASP.NET Core Kestrel adapter mounting Homealo Voice signaling (/ws/voice, /api/voice/rooms)
/// and managing the companion Host UDP Relay server for WireGuard star-topology fallback.
/// </summary>
public sealed class VoiceWebAdapter : IAsyncDisposable
{
    private readonly VoiceSignalingHub _hub = new();
    private readonly VoiceUdpRelayServer _relay;
    private bool _disposed;

    public VoiceSignalingHub Hub => _hub;
    public VoiceUdpRelayServer Relay => _relay;
    public int RelayUdpPort => _relay.BoundPort;

    public VoiceWebAdapter()
    {
        _relay = new VoiceUdpRelayServer(_hub);
        _hub.ResolveHostRelayUdpPort = () => _relay.BoundPort;
    }

    public int StartRelay(IReadOnlyList<NetworkAdapterInfo> bindAdapters, int requestedUdpPort, CancellationToken ct = default) =>
        _relay.Start(bindAdapters, requestedUdpPort, ct);

    public void MapEndpoints(WebApplication app)
    {
        app.MapGet("/api/voice/rooms", async context =>
        {
            context.Response.Headers.CacheControl = "no-store, no-cache";
            context.Response.ContentType = "application/json; charset=utf-8";
            var dto = new VoiceRoomsResponseDto(_hub.ListRooms(), _relay.BoundPort);
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(dto, VoiceJsonContext.Default.VoiceRoomsResponseDto);
            await context.Response.Body.WriteAsync(payload, context.RequestAborted);
        });

        app.Map("/ws/voice", HandleWebSocketAsync);
    }

    private async Task HandleWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string room = context.Request.Query["room"].ToString().Trim();
        string name = context.Request.Query["name"].ToString().Trim();
        if (room.Length == 0 || name.Length == 0)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("room and name query parameters are required", context.RequestAborted);
            return;
        }

        string observedIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
        using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync();
        await _hub.HandleWebSocketAsync(ws, room, name, observedIp, context.RequestAborted);
    }

    private static string NormalizeRemoteIp(IPAddress? ip)
    {
        if (ip is null) return "127.0.0.1";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.Equals(IPAddress.IPv6Loopback)) return "127.0.0.1";
        return ip.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _relay.DisposeAsync();
        await _hub.DisposeAsync();
    }
}
