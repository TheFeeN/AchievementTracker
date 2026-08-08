using System.Text.Json;

namespace AchievementTracker.Core.XboxLive;

public enum RtaFrameType
{
    Unknown = 0,
    SubscribeResponse = 1,
    UnsubscribeResponse = 2,
    Event = 3,

    /// <summary>The service's "data may have been lost — resync via REST" control frame
    /// (type 4). Microsoft's SDK reads nothing beyond the type element, so it must parse
    /// even as a bare <c>[4]</c> (adopted 8 Aug 2026 from the RTA capability review).</summary>
    Resync = 4,
}

/// <summary>
/// One parsed RTA V2 frame. The wire shapes are the ones the 25 July 2026 live probe
/// captured (docs/RTA-RESEARCH.md): subscribe <c>[1,seq,"uri"]</c> is acknowledged
/// <c>[1,seq,0,subId,initialPayload]</c> or rejected <c>[1,seq,&lt;code&gt;,"message"]</c>;
/// events push as <c>[3,subId,payload]</c>; <c>[4]</c> is the Resync loss signal.
/// <see cref="Payload"/> is a detached clone — safe to hold after parsing.
/// </summary>
public sealed record RtaFrame(
    RtaFrameType Type,
    int RawType,
    int? Sequence,
    int? Status,
    int? SubscriptionId,
    JsonElement? Payload,
    string? ErrorMessage);

/// <summary>Failure surfaced by the RTA connection (subscribe rejected, timed out, not open).</summary>
public sealed class RtaException : Exception
{
    public RtaException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    /// <summary>The RTA error code from a rejection frame, when one was given.</summary>
    public int? StatusCode { get; }
}

/// <summary>
/// Builds and parses the RTA V2 numbered-array frames. Parsing is tolerant: a frame the
/// service shapes unexpectedly yields <see cref="RtaFrameType.Unknown"/> or null rather
/// than an exception, so a protocol surprise can never kill the receive loop.
/// </summary>
public static class RtaFrames
{
    public static string Subscribe(int sequence, string resourceUri) =>
        JsonSerializer.Serialize(new object[] { 1, sequence, resourceUri });

    public static string Unsubscribe(int sequence, int subscriptionId) =>
        JsonSerializer.Serialize(new object[] { 2, sequence, subscriptionId });

    /// <summary>Parses an incoming frame; null when the text is not a usable RTA array.</summary>
    public static RtaFrame? TryParse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 1)
                return null;
            if (!TryReadInt(root[0], out var rawType))
                return null;

            // Resync is read from the type element alone — a bare [4] is a complete,
            // meaningful frame. Every other type keeps the original two-element minimum.
            if (rawType == 4)
                return new RtaFrame(RtaFrameType.Resync, rawType, null, null, null, null, null);
            if (root.GetArrayLength() < 2)
                return null;

            return rawType switch
            {
                1 or 2 => ParseResponse(root, rawType),
                3 => ParseEvent(root),
                _ => new RtaFrame(RtaFrameType.Unknown, rawType, null, null, null, null, null),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RtaFrame ParseResponse(JsonElement root, int rawType)
    {
        var type = rawType == 1 ? RtaFrameType.SubscribeResponse : RtaFrameType.UnsubscribeResponse;
        int? sequence = root.GetArrayLength() > 1 && TryReadInt(root[1], out var seq) ? seq : null;
        int? status = root.GetArrayLength() > 2 && TryReadInt(root[2], out var code) ? code : null;
        int? subscriptionId = null;
        JsonElement? payload = null;
        string? errorMessage = null;

        if (status == 0)
        {
            if (root.GetArrayLength() > 3 && TryReadInt(root[3], out var subId))
                subscriptionId = subId;
            if (root.GetArrayLength() > 4 && root[4].ValueKind != JsonValueKind.Null)
                payload = root[4].Clone();
        }
        else if (root.GetArrayLength() > 3 && root[3].ValueKind == JsonValueKind.String)
        {
            errorMessage = root[3].GetString();
        }

        return new RtaFrame(type, rawType, sequence, status, subscriptionId, payload, errorMessage);
    }

    private static RtaFrame ParseEvent(JsonElement root)
    {
        int? subscriptionId = TryReadInt(root[1], out var subId) ? subId : null;
        JsonElement? payload = root.GetArrayLength() > 2 && root[2].ValueKind != JsonValueKind.Null
            ? root[2].Clone()
            : null;
        return new RtaFrame(RtaFrameType.Event, 3, null, null, subscriptionId, payload, null);
    }

    private static bool TryReadInt(JsonElement element, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }
}
