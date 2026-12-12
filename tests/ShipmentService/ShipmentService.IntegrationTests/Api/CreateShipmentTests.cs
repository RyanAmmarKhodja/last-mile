using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LastMile.Shipments.DTOs;
using LastMile.Shipments.Enums;
using LastMile.Shipments.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LastMile.Shipments.IntegrationTests.Api;

// =====================================================================================================================
// POST /api/v1/shipments, end to end
// ---------------------------------------------------------------------------------------------------------------------
// The unit tests already prove the business rules of CreateAsync (blank addresses, suspended sender...). We do NOT
// repeat them all here: integration tests are slower, so we spend them on what unit tests can't see:
//   * HTTP: status codes, Location header, JSON shape, model validation from [Range]/[Required] attributes;
//   * the real database: the row and its history are really committed;
//   * the outbox: the event row is committed in the SAME transaction, with the right topic, key and payload;
//   * real downstream calls: the M2M bearer token is sent, failures and timeouts become 503.
//
// Rule of thumb, the "testing pyramid": many fast unit tests for logic, fewer integration tests for wiring.
// =====================================================================================================================

public class CreateShipmentTests(ShipmentApiFactory factory) : IntegrationTestBase(factory)
{
    [Fact]
    public async Task Create_ValidRequest_Returns201WithLocationAndCommitsShipment()
    {
        // Arrange
        var (senderUserId, recipientProfileId, recipientEmail) = GivenSenderAndRecipient();
        var client = AsClient(senderUserId);

        // Act: a real HTTP POST with a JSON body, through routing, auth, model binding, the controller...
        var response = await client.PostAsJsonAsync("/api/v1/shipments",
            new { recipientEmail, weightKg = 4.567, notes = "Fragile" }, Json);

        // Assert: HTTP contract
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ShipmentDto>(Json);
        Assert.NotNull(body);
        Assert.Equal(ShipmentStatus.CREATED, body.Status);
        Assert.Equal(recipientProfileId, body.RecipientId);
        Assert.Equal("1 Sender St", body.OriginAddress);   // came from the stubbed ProfileService, over HTTP
        Assert.Equal(4.57m, body.WeightKg);                // rounded to 2 decimals by ShipmentRules
        Assert.EndsWith($"/api/v1/shipments/{body.Id}", response.Headers.Location?.ToString());

        // Assert: the Location header really points to the new shipment (follow it like a client would)
        var fetched = await client.GetFromJsonAsync<ShipmentDto>(response.Headers.Location, Json);
        Assert.Equal(body.TrackingNumber, fetched!.TrackingNumber);

        // Assert: what Postgres actually holds
        var row = await WithDb(db => db.Shipments.Include(s => s.StatusHistory).AsNoTracking().SingleAsync());
        Assert.Equal("CREATED", row.CurrentStatus);
        Assert.Equal(4.57m, row.WeightKg); // numeric(10,2) column: a real DB could have rounded/truncated differently
        var history = Assert.Single(row.StatusHistory);
        Assert.Equal("Fragile", history.Notes);
        Assert.Equal(senderUserId.ToString(), history.ActorId); // the "sub" claim of our JWT
    }

    [Fact]
    public async Task Create_ValidRequest_CommitsShipmentCreatedEventToOutbox()
    {
        var (senderUserId, _, recipientEmail) = GivenSenderAndRecipient();
        var client = AsClient(senderUserId);
        // The app uses this header as the event's correlation id, to trace a request across services.
        client.DefaultRequestHeaders.Add("X-Request-Id", "trace-me-123");

        var response = await client.PostAsJsonAsync("/api/v1/shipments", new { recipientEmail, weightKg = 2 }, Json);
        var shipment = (await response.Content.ReadFromJsonAsync<ShipmentDto>(Json))!;

        // The outbox row is what OutboxRelay will later send to Kafka. If it's right, the event is right.
        var message = Assert.Single(await OutboxRows());
        Assert.Equal("shipment.lifecycle.v1", message.Topic);
        Assert.Equal("ShipmentCreated", message.EventType);
        Assert.Equal(shipment.Id.ToString(), message.MessageKey); // key = shipmentId keeps per-shipment ordering in Kafka
        Assert.Equal("trace-me-123", message.CorrelationId);
        Assert.Null(message.PublishedAt);                         // not sent yet: the relay is disabled in tests

        // The payload column holds the full JSON envelope (shared/LastMile.Contracts/EventEnvelope.cs):
        //   { eventId, type, schemaVersion, source, occurredAt, correlationId, subject, data: { ...the event... } }
        // (The first version of this test looked for "payload" instead of "data" and failed: a wrong assumption
        //  about a contract, caught by running the test against the real serializer.)
        using var envelope = JsonDocument.Parse(message.Payload);
        Assert.Equal("shipment-service", envelope.RootElement.GetProperty("source").GetString());
        var data = envelope.RootElement.GetProperty("data");
        Assert.Equal(shipment.TrackingNumber, data.GetProperty("trackingNumber").GetString());
    }

    [Fact]
    public async Task Create_CallsDownstreamServicesWithM2MBearerToken()
    {
        var (senderUserId, _, recipientEmail) = GivenSenderAndRecipient();

        await AsClient(senderUserId).PostAsJsonAsync("/api/v1/shipments", new { recipientEmail, weightKg = 1 }, Json);

        // WireMock records every request it received. We can inspect paths, headers, bodies...
        var profileCalls = Factory.Downstream.LogEntries
            .Where(e => e.RequestMessage?.Path.StartsWith("/api/v1/profiles/") == true)
            .ToList();
        Assert.NotEmpty(profileCalls);
        Assert.All(profileCalls, call =>
            Assert.Equal($"Bearer {DownstreamStubs.M2MToken}", call.RequestMessage!.Headers!["Authorization"].Single()));
    }

    [Theory]
    [InlineData(0)]       // [Range(0.01, 100_000)] on CreateShipmentDto.WeightKg
    [InlineData(-1)]
    [InlineData(100_001)]
    public async Task Create_WeightOutOfRange_Returns400ValidationProblem(decimal weightKg)
    {
        // These attributes are enforced by [ApiController] model validation, BEFORE ShipmentService runs.
        // A unit test calling CreateAsync directly never goes through it: only an HTTP-level test can check it.
        var response = await AsClient(Guid.NewGuid()).PostAsJsonAsync("/api/v1/shipments",
            new { recipientEmail = "r@example.com", weightKg }, Json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>();
        Assert.Contains("WeightKg", problem!.Errors.Keys);
        Assert.Equal(0, await WithDb(db => db.Shipments.CountAsync()));
    }

    [Fact]
    public async Task Create_SuspendedSender_Returns409ProblemAndCommitsNothing()
    {
        // Checks the mapping ConflictException → 409 problem+json done by ApiExceptionHandler.
        var senderUserId = Guid.NewGuid();
        DownstreamStubs.ClientProfile(Factory.Downstream, Guid.NewGuid(), senderUserId, "1 St", status: "SUSPENDED");

        var response = await AsClient(senderUserId).PostAsJsonAsync("/api/v1/shipments",
            new { recipientEmail = "r@example.com", weightKg = 1 }, Json);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Contains("SUSPENDED", problem!.Detail);
        Assert.Equal(0, await WithDb(db => db.Shipments.CountAsync()));
        Assert.Empty(await OutboxRows());
    }

    [Fact]
    public async Task Create_ProfileServiceReturns500_Returns503()
    {
        DownstreamStubs.Failing(Factory.Downstream, "/api/v1/profiles/");

        var response = await AsClient(Guid.NewGuid()).PostAsJsonAsync("/api/v1/shipments",
            new { recipientEmail = "r@example.com", weightKg = 1 }, Json);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Equal("Dependency unavailable", problem!.Title);
    }

    [Fact]
    public async Task Create_ProfileServiceTooSlow_TimesOutAndReturns503()
    {
        // A REAL timeout: the HttpClient configured in Program.cs (1 s here) gives up on WireMock's 3 s delay.
        // This proves the "fail fast instead of hanging" requirement, which no unit test can.
        DownstreamStubs.Slow(Factory.Downstream, "/api/v1/profiles/");

        var response = await AsClient(Guid.NewGuid()).PostAsJsonAsync("/api/v1/shipments",
            new { recipientEmail = "r@example.com", weightKg = 1 }, Json);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Contains("timed out", problem!.Detail);
    }
}
