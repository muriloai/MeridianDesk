using System.Text.Json;
using System.Text.Json.Nodes;
using MeridianDesk.Core.Ports;

namespace MeridianDesk.Infrastructure.Sync;

/// <summary>
/// Single canonical versioned JSON codec shared by PrivateVault, RecordTransfer,
/// DeletionReview, and ChangeHistory so entity schema evolution stays isolated.
/// </summary>
public sealed class RecordVersionedCodec : IRecordVersionedCodec
{
    public const int DefaultPayloadSchemaVersion = 1;
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    public int CurrentPayloadSchemaVersion => DefaultPayloadSchemaVersion;

    public string SerializeEntity(object entity, int? targetSchemaVersion = null)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return JsonSerializer.Serialize(entity, entity.GetType(), WebOptions);
    }

    public T? DeserializeEntity<T>(string json, int payloadSchemaVersion = 1) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        return JsonSerializer.Deserialize<T>(json, WebOptions);
    }

    public string NormalizeCanonicalJson(string json, params string[] propertiesToStrip)
    {
        var node = JsonNode.Parse(json);
        if (node is null)
            return "{}";

        if (propertiesToStrip.Length > 0)
        {
            var stripSet = new HashSet<string>(propertiesToStrip, StringComparer.OrdinalIgnoreCase);
            StripPropertiesRecursive(node, stripSet);
        }

        var canonical = CanonicalizeNode(node);
        return canonical?.ToJsonString(WebOptions) ?? "{}";
    }

    private static void StripPropertiesRecursive(JsonNode node, HashSet<string> stripSet)
    {
        if (node is JsonObject obj)
        {
            foreach (var prop in obj.ToList())
            {
                if (stripSet.Contains(prop.Key))
                {
                    obj.Remove(prop.Key);
                }
                else if (prop.Value is not null)
                {
                    StripPropertiesRecursive(prop.Value, stripSet);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var child in arr)
            {
                if (child is not null)
                    StripPropertiesRecursive(child, stripSet);
            }
        }
    }

    private static JsonNode? CanonicalizeNode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var sorted = new JsonObject();
            foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                sorted[kv.Key] = CanonicalizeNode(kv.Value);
            }
            return sorted;
        }
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var child in arr)
            {
                copy.Add(CanonicalizeNode(child));
            }
            return copy;
        }
        return node?.DeepClone();
    }
}
