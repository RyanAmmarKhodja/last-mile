using System.Text.Json.Nodes;
using LastMile.Shipments.ContractTests.Infrastructure;

namespace LastMile.Shipments.ContractTests.Events;

// =====================================================================================================================
// Tests for the compatibility checker itself
// ---------------------------------------------------------------------------------------------------------------------
// EventSchemaContractTests trusts SchemaCompatibility to say "breaking" or "additive". If the checker had a bug and
// called everything "additive", every contract test would stay green while protecting nothing. So the tool that
// guards the contract gets its own small tests: TEST YOUR TEST TOOLING.
//
// Each test takes a tiny "approved" schema, applies ONE kind of change, and checks the verdict. Read them as the
// rulebook for changing an event: they are the table in documents/kafka-architecture.md §4, made executable.
// =====================================================================================================================

public class SchemaEvolutionRulesTests
{
    // A miniature event: { "driverId": uuid (required), "notes": string|null (optional) }
    private const string Approved = """
        {
          "type": "object",
          "properties": {
            "driverId": { "type": "string", "format": "uuid" },
            "notes":    { "type": ["string", "null"] },
            "status":   { "enum": ["DISPATCHED", "DELIVERED"] }
          },
          "required": ["driverId", "status"]
        }
        """;

    [Fact]
    public void IdenticalSchema_NoChanges()
    {
        Assert.Empty(SchemaCompatibility.Compare(Parse(Approved), Parse(Approved)));
    }

    [Fact]
    public void AddOptionalField_IsAdditive()
    {
        var current = Edit(s => s["properties"]!["vehicleId"] = new JsonObject { ["type"] = new JsonArray("string", "null") });

        var change = Assert.Single(SchemaCompatibility.Compare(Parse(Approved), current));

        Assert.Equal(ChangeKind.Additive, change.Kind);
        Assert.Equal("$.vehicleId", change.Path);
    }

    [Fact]
    public void AddRequiredField_IsBreaking()
    {
        // In C#: adding `Guid VehicleId` WITHOUT a default value to the record. Events already in Kafka don't have it,
        // so a consumer built with the new record (RespectRequiredConstructorParameters) would reject them.
        var current = Edit(s =>
        {
            s["properties"]!["vehicleId"] = new JsonObject { ["type"] = "string" };
            s["required"]!.AsArray().Add("vehicleId");
        });

        Assert.Equal(ChangeKind.Breaking, Assert.Single(SchemaCompatibility.Compare(Parse(Approved), current)).Kind);
    }

    [Fact]
    public void RenameField_IsBreaking()
    {
        // A rename looks like "remove driverId + add courierId". The removal is what breaks old consumers.
        var current = Edit(s =>
        {
            var props = s["properties"]!.AsObject();
            props["courierId"] = props["driverId"]!.DeepClone();
            props.Remove("driverId");
            s["required"] = new JsonArray("courierId", "status");
        });

        var changes = SchemaCompatibility.Compare(Parse(Approved), current);

        Assert.Contains(changes, c => c is { Kind: ChangeKind.Breaking, Path: "$.driverId" });
    }

    [Fact]
    public void MakeFieldNullable_IsBreaking()
    {
        // Old consumers assume driverId is always a uuid; now null may arrive.
        var current = Edit(s => s["properties"]!["driverId"]!["type"] = new JsonArray("string", "null"));

        Assert.Equal(ChangeKind.Breaking, Assert.Single(SchemaCompatibility.Compare(Parse(Approved), current)).Kind);
    }

    [Fact]
    public void MakeNullableFieldNonNullable_IsAdditive()
    {
        // Narrowing is safe: every value the new producer sends was already acceptable to old consumers.
        var current = Edit(s => s["properties"]!["notes"]!["type"] = "string");

        Assert.Equal(ChangeKind.Additive, Assert.Single(SchemaCompatibility.Compare(Parse(Approved), current)).Kind);
    }

    [Fact]
    public void ChangeType_IsBreaking()
    {
        var current = Edit(s => s["properties"]!["driverId"] = new JsonObject { ["type"] = "integer" });

        Assert.Contains(SchemaCompatibility.Compare(Parse(Approved), current), c => c.Kind == ChangeKind.Breaking);
    }

    [Fact]
    public void AddEnumValue_IsBreaking()
    {
        var current = Edit(s => s["properties"]!["status"]!["enum"]!.AsArray().Add("LOST"));

        var change = Assert.Single(SchemaCompatibility.Compare(Parse(Approved), current));

        Assert.Equal(ChangeKind.Breaking, change.Kind);
        Assert.Contains("LOST", change.Description);
    }

    [Fact]
    public void ChangesInsideNestedObjects_AreFound()
    {
        // Real events nest the payload under "data"; the checker must recurse.
        var approved = Parse($$"""{ "type": "object", "properties": { "data": {{Approved}} }, "required": ["data"] }""");
        var current = approved.DeepClone();
        current["properties"]!["data"]!["properties"]!.AsObject().Remove("driverId");

        var change = Assert.Single(SchemaCompatibility.Compare(approved, current));

        Assert.Equal("$.data.driverId", change.Path);
    }

    private static JsonNode Parse(string json) => JsonNode.Parse(json)!;

    private static JsonNode Edit(Action<JsonNode> change)
    {
        var copy = Parse(Approved);
        change(copy);
        return copy;
    }
}
