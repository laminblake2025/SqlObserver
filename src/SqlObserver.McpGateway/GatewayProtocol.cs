using System.Net.ServerSentEvents;
using System.Text.Json;
using SqlObserver.Mcp;

namespace SqlObserver.McpGateway;

internal sealed record GatewayProtocol(string Method, string? Tool)
{
    private static readonly HashSet<string> Tools = McpCatalog.Definitions.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
    internal static GatewayProtocol? Parse(ReadOnlyMemory<byte> bytes)
    {
        using JsonDocument json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        JsonElement root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || String(root, "jsonrpc") != "2.0" ||
            root.EnumerateObject().Any(p => p.Name is not ("jsonrpc" or "id" or "method" or "params"))) return null;
        string? method = String(root, "method");
        if (method is "server/discover" or "initialize" or "notifications/initialized" or "notifications/cancelled" or "ping" or "tools/list")
            return new(method, null);
        if (method != "tools/call" || !root.TryGetProperty("params", out JsonElement parameters) ||
            parameters.ValueKind != JsonValueKind.Object || parameters.EnumerateObject().Any(p => p.Name is not ("name" or "arguments" or "_meta"))) return null;
        string? name = String(parameters, "name");
        return name is not null && Tools.Contains(name) ? new(method, name) : null;
    }

    // The trusted endpoint can still run a different release. Withhold incompatible
    // discovery responses so an approved gateway cannot advertise newly added tools.
    internal bool AcceptsResponse(string mediaType, byte[] data)
    {
        if (Method is not ("server/discover" or "initialize" or "tools/list")) return true;
        try
        {
            if (mediaType == "application/json")
            {
                using var response = JsonDocument.Parse(data);
                return MatchesCatalog(response.RootElement);
            }
            using var stream = new MemoryStream(data, writable: false);
            using var events = SseParser.Create(stream).Enumerate().GetEnumerator();
            if (!events.MoveNext() || events.Current.EventType != "message") return false;
            using var message = JsonDocument.Parse(events.Current.Data);
            return MatchesCatalog(message.RootElement) && !events.MoveNext();
        }
        catch (JsonException) { return false; }
    }

    private bool MatchesCatalog(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object) return false;
        if (!envelope.TryGetProperty("result", out JsonElement result))
            return envelope.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object;
        if (result.ValueKind != JsonValueKind.Object) return false;
        if (Method == "tools/list")
        {
            return result.TryGetProperty("tools", out JsonElement tools) && tools.ValueKind == JsonValueKind.Array &&
                tools.EnumerateArray().All(tool => tool.ValueKind == JsonValueKind.Object &&
                    String(tool, "name") is { } name && Tools.Contains(name));
        }
        JsonElement info;
        if (Method == "initialize")
        {
            if (!result.TryGetProperty("serverInfo", out info)) return false;
        }
        else if (!result.TryGetProperty("_meta", out JsonElement metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("io.modelcontextprotocol/serverInfo", out info)) return false;

        return info.ValueKind == JsonValueKind.Object && String(info, "version") == McpCatalog.ServerVersion;
    }

    private static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
