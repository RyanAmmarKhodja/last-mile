using System.Text.Json.Nodes;

namespace LastMile.Shipments.ContractTests.Infrastructure;

// =====================================================================================================================
// "IS THE NEW SCHEMA STILL COMPATIBLE WITH THE APPROVED ONE?"
// ---------------------------------------------------------------------------------------------------------------------
// This is a small, readable version of the check the Confluent Schema Registry runs in production with
// FORWARD_TRANSITIVE compatibility, plus this repo's extra rule about new fields (documents/kafka-architecture.md §4).
//
// FORWARD compatibility, in one sentence:
//     "A consumer built against the OLD schema must be able to read data written with the NEW schema."
// Producers upgrade first and consumers catch up later, so every change must be safe for the consumers that haven't
// upgraded yet.
//
// Applied field by field (OLD = approved, NEW = generated from the C# records today):
//
//   Change                                   Verdict    Why
//   ---------------------------------------  ---------  ----------------------------------------------------------
//   field added, optional                    ADDITIVE   old consumers ignore unknown fields (tolerant reader)
//   field added, REQUIRED                    BREAKING   repo rule: NEW consumers would fail on OLD events still in
//                                                       the topic; give the C# parameter a default value
//   field removed or renamed                 BREAKING   old consumers still expect it
//   field type changed / made nullable       BREAKING   old consumers can't parse the new values
//   required field made optional             BREAKING   new data may omit what old consumers need
//   enum value added                         BREAKING   old consumers don't know the new value
//   field made non-nullable / enum value     ADDITIVE   new data is a subset of what old consumers accept
//     removed (narrowing)
//
// Why write this when the registry already does it? Because the registry only says no at PUBLISH time (or in the CI
// step that registers schemas). This test gives the same verdict on your machine, before you even open a PR, and
// tells you WHICH field and WHY.
// =====================================================================================================================

public enum ChangeKind { Additive, Breaking }

public sealed record SchemaChange(ChangeKind Kind, string Path, string Description)
{
    public override string ToString() => $"[{Kind}] {Path}: {Description}";
}

public static class SchemaCompatibility
{
    /// <summary>Every difference between the approved schema and the current one, classified.</summary>
    public static IReadOnlyList<SchemaChange> Compare(JsonNode approved, JsonNode current)
    {
        var changes = new List<SchemaChange>();
        CompareNode(approved.AsObject(), current.AsObject(), "$", changes);
        return changes;
    }

    private static void CompareNode(JsonObject oldNode, JsonObject newNode, string path, List<SchemaChange> changes)
    {
        // ---- type: the values NEW allows must all be allowed by OLD
        var oldTypes = Types(oldNode);
        var newTypes = Types(newNode);
        if (oldTypes.Count > 0 || newTypes.Count > 0)
        {
            var widened = newTypes.Except(oldTypes).ToList();
            if (widened.Count > 0)
                changes.Add(new(ChangeKind.Breaking, path,
                    $"type [{string.Join(", ", oldTypes)}] became [{string.Join(", ", newTypes)}]: old consumers can't read '{string.Join(", ", widened)}'"));
            else if (oldTypes.Except(newTypes).Any())
                changes.Add(new(ChangeKind.Additive, path, $"type narrowed to [{string.Join(", ", newTypes)}]"));
        }

        // ---- format (e.g. "uuid", "date-time")
        var oldFormat = oldNode["format"]?.GetValue<string>();
        var newFormat = newNode["format"]?.GetValue<string>();
        if (oldFormat != newFormat)
            changes.Add(new(ChangeKind.Breaking, path, $"format '{oldFormat}' became '{newFormat}'"));

        // ---- enum values: adding one breaks old consumers, removing one is safe
        if (oldNode["enum"] is JsonArray oldEnum && newNode["enum"] is JsonArray newEnum)
        {
            var oldValues = oldEnum.Select(v => v?.ToJsonString()).ToHashSet();
            var newValues = newEnum.Select(v => v?.ToJsonString()).ToHashSet();
            foreach (var added in newValues.Except(oldValues))
                changes.Add(new(ChangeKind.Breaking, path, $"enum value {added} added: old consumers don't know it"));
            foreach (var removed in oldValues.Except(newValues))
                changes.Add(new(ChangeKind.Additive, path, $"enum value {removed} no longer produced"));
        }

        // ---- object properties
        var oldProps = oldNode["properties"] as JsonObject ?? [];
        var newProps = newNode["properties"] as JsonObject ?? [];
        var oldRequired = Required(oldNode);
        var newRequired = Required(newNode);

        foreach (var (name, oldProp) in oldProps)
        {
            var propPath = $"{path}.{name}";
            if (newProps[name] is not JsonObject newProp)
            {
                changes.Add(new(ChangeKind.Breaking, propPath, "field removed or renamed: old consumers still read it"));
                continue;
            }
            if (oldRequired.Contains(name) && !newRequired.Contains(name))
                changes.Add(new(ChangeKind.Breaking, propPath, "was required, now optional: old consumers rely on it being there"));
            CompareNode(oldProp!.AsObject(), newProp, propPath, changes); // recurse: e.g. into "data"
        }

        foreach (var (name, _) in newProps.Where(p => !oldProps.ContainsKey(p.Key)))
        {
            var propPath = $"{path}.{name}";
            changes.Add(newRequired.Contains(name)
                ? new(ChangeKind.Breaking, propPath,
                    "new REQUIRED field: events already in the topic don't have it. Give the C# parameter a default value (e.g. `string? X = null`)")
                : new(ChangeKind.Additive, propPath, "new optional field"));
        }

        // ---- arrays
        if (oldNode["items"] is JsonObject oldItems && newNode["items"] is JsonObject newItems)
            CompareNode(oldItems, newItems, $"{path}[]", changes);
    }

    // "type" can be a string ("string") or an array (["string", "null"]); normalise to a set.
    private static HashSet<string> Types(JsonObject node) => node["type"] switch
    {
        JsonArray array => array.Select(t => t!.GetValue<string>()).ToHashSet(),
        JsonValue value => [value.GetValue<string>()],
        _ => []
    };

    private static HashSet<string> Required(JsonObject node) =>
        (node["required"] as JsonArray)?.Select(r => r!.GetValue<string>()).ToHashSet() ?? [];
}
