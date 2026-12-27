using System.Text.Json.Serialization;

namespace Homealo.Clipboard;

public sealed record ClipboardItem(
    string Id,
    string Text,
    string? Note,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string SourceDevice,
    bool IsPinned);

public sealed class LegacyHistoryJsonItem
{
    public string? Id { get; set; }
    public string? Text { get; set; }
    public string? Note { get; set; }
    public string? CreatedAt { get; set; }
}

public sealed record StreamLinkInfo(
    string? Url,
    bool IsMedia,
    bool IsDouyin,
    string? ProtocolLabel,
    DateTimeOffset? ExpireAtUtc,
    string? ExpireSource,
    bool IsExpired,
    string? RemainingText,
    string? SpecSummary)
{
    public static readonly StreamLinkInfo Empty = new(null, false, false, null, null, null, false, null, null);
}

public sealed record ClipboardAddRequest(string Text, string? Note = null, string? SourceDevice = null);

public sealed record ClipboardDeleteManyRequest(string[] Ids);

public sealed record ClipboardPinRequest(string Id, bool IsPinned);

public sealed record ClipboardImportRequest(List<LegacyHistoryJsonItem> Items);

public sealed record ClipboardImportResultDto(int Imported, int Skipped, int TotalAfter);

public sealed record ClipboardListResponseDto(bool Ok, List<ClipboardItem> Items);

public sealed record ClipboardMutationResponseDto(bool Ok, ClipboardItem? Item, int AffectedCount, string? Error = null);

public sealed record ClipboardWsEnvelope<T>(string Type, T Data);

public sealed class ClipboardWsInboundMessage
{
    public string? Type { get; set; }
    public string? Id { get; set; }
    public string[]? Ids { get; set; }
    public string? Text { get; set; }
    public string? Note { get; set; }
    public string? SourceDevice { get; set; }
    public bool? IsPinned { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ClipboardItem))]
[JsonSerializable(typeof(List<ClipboardItem>))]
[JsonSerializable(typeof(LegacyHistoryJsonItem))]
[JsonSerializable(typeof(List<LegacyHistoryJsonItem>))]
[JsonSerializable(typeof(ClipboardAddRequest))]
[JsonSerializable(typeof(ClipboardDeleteManyRequest))]
[JsonSerializable(typeof(ClipboardPinRequest))]
[JsonSerializable(typeof(ClipboardImportRequest))]
[JsonSerializable(typeof(ClipboardImportResultDto))]
[JsonSerializable(typeof(ClipboardListResponseDto))]
[JsonSerializable(typeof(ClipboardMutationResponseDto))]
[JsonSerializable(typeof(ClipboardWsInboundMessage))]
[JsonSerializable(typeof(ClipboardWsEnvelope<List<ClipboardItem>>))]
[JsonSerializable(typeof(ClipboardWsEnvelope<ClipboardItem>))]
[JsonSerializable(typeof(ClipboardWsEnvelope<string>))]
[JsonSerializable(typeof(ClipboardWsEnvelope<string[]>))]
public sealed partial class ClipboardJsonContext : JsonSerializerContext;
