using System.Text.Json.Serialization;

namespace Homealo.Games.Core;

public sealed record MiniGameDescriptor(
    string Id,
    string Name,
    string Icon,
    string Subtitle,
    string Description,
    bool SupportsSinglePlayer,
    bool SupportsAuthoritativeMultiplayer,
    string WebSocketPath);

/// <summary>
/// Extensible mini-game plugin contract. New games implement this interface in an independent class library
/// and register with MiniGameRegistry to plug into the Games Hub and Host endpoints.
/// </summary>
public interface IMiniGameModule
{
    MiniGameDescriptor Descriptor { get; }
}

public sealed class MiniGameRegistry
{
    private readonly List<IMiniGameModule> _modules = [];
    private readonly Lock _gate = new();

    public void Register(IMiniGameModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        lock (_gate)
        {
            if (!_modules.Any(m => string.Equals(m.Descriptor.Id, module.Descriptor.Id, StringComparison.OrdinalIgnoreCase)))
                _modules.Add(module);
        }
    }

    public List<MiniGameDescriptor> ListDescriptors()
    {
        lock (_gate)
            return [.. _modules.Select(static m => m.Descriptor)];
    }

    public IMiniGameModule? Find(string id)
    {
        lock (_gate)
            return _modules.FirstOrDefault(m => string.Equals(m.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record OnlineGameRoomSummary(
    string GameId,
    string RoomId,
    string Mode,
    string? RedPlayer,
    string? BlackPlayer,
    int SpectatorCount,
    int MoveCount,
    bool IsOver,
    string StatusText);

public sealed record GamesCatalogResponseDto(
    bool Ok,
    List<MiniGameDescriptor> Games,
    List<OnlineGameRoomSummary> Rooms);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(MiniGameDescriptor))]
[JsonSerializable(typeof(List<MiniGameDescriptor>))]
[JsonSerializable(typeof(OnlineGameRoomSummary))]
[JsonSerializable(typeof(List<OnlineGameRoomSummary>))]
[JsonSerializable(typeof(GamesCatalogResponseDto))]
public sealed partial class GamesCoreJsonContext : JsonSerializerContext;
