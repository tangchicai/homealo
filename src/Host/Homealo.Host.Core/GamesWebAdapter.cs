using System.Net.WebSockets;
using System.Text.Json;
using Homealo.Games.Core;
using Homealo.Games.Xiangqi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Homealo.Host.Core;

/// <summary>
/// Slim Kestrel host adapter mounting the extensible Mini-Game Hub catalog (/api/games/catalog, /api/games/rooms)
/// and the authoritative anti-cheat Xiangqi multiplayer WebSocket endpoint (/ws/games/xiangqi).
/// </summary>
public sealed class GamesWebAdapter : IAsyncDisposable
{
    private readonly MiniGameRegistry _registry;
    private readonly XiangqiOnlineHub _xiangqiHub = new();
    private bool _disposed;

    public MiniGameRegistry Registry => _registry;
    public XiangqiOnlineHub XiangqiHub => _xiangqiHub;

    public GamesWebAdapter(MiniGameRegistry? registry = null)
    {
        _registry = registry ?? new MiniGameRegistry();
        _registry.Register(new XiangqiGameModule());
    }

    public void MapEndpoints(WebApplication app)
    {
        app.MapGet("/api/games/catalog", async context =>
        {
            context.Response.Headers.CacheControl = "no-store, no-cache";
            context.Response.ContentType = "application/json; charset=utf-8";
            var dto = new GamesCatalogResponseDto(true, _registry.ListDescriptors(), _xiangqiHub.ListRooms());
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(dto, GamesCoreJsonContext.Default.GamesCatalogResponseDto);
            await context.Response.Body.WriteAsync(payload, context.RequestAborted);
        });

        app.MapGet("/api/games/rooms", async context =>
        {
            context.Response.Headers.CacheControl = "no-store, no-cache";
            context.Response.ContentType = "application/json; charset=utf-8";
            List<OnlineGameRoomSummary> rooms = _xiangqiHub.ListRooms();
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(rooms, GamesCoreJsonContext.Default.ListOnlineGameRoomSummary);
            await context.Response.Body.WriteAsync(payload, context.RequestAborted);
        });

        app.Map("/ws/games/xiangqi", HandleXiangqiWebSocketAsync);
    }

    private async Task HandleXiangqiWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string room = context.Request.Query["room"].ToString();
        string name = context.Request.Query["name"].ToString();
        string modeRaw = context.Request.Query["mode"].ToString().Trim().ToLowerInvariant();
        string role = context.Request.Query["role"].ToString();
        string token = context.Request.Query["token"].ToString();

        XiangqiMode mode = modeRaw switch
        {
            "normal" => XiangqiMode.Normal,
            "full" or "fullblind" => XiangqiMode.FullBlind,
            _ => XiangqiMode.SemiBlind
        };

        using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync();
        await _xiangqiHub.HandleWebSocketAsync(ws, room, name, mode, role, token, context.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _xiangqiHub.DisposeAsync();
    }
}
