using System.Net;
using System.Net.Http.Json;
using LastMile.Shipments.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace LastMile.Shipments.IntegrationTests.Api;

// =====================================================================================================================
// Startup, authentication and authorization: the HTTP pipeline AROUND ShipmentService
// ---------------------------------------------------------------------------------------------------------------------
// None of this was visible to the unit tests, because it lives in Program.cs and in controller attributes:
//   * does the app even START (DI graph valid, migrations apply to a real Postgres)?
//   * is a missing / forged / expired token rejected with 401?
//   * does [Authorize(Roles = ...)] reject the wrong role with 403?
//   * is public tracking really public?
//
// 401 vs 403, worth remembering:
//   401 Unauthorized = "I don't know who you are"  (no token, bad signature, expired...)
//   403 Forbidden    = "I know who you are, and you may not do this" (valid token, wrong role or not your shipment)
// =====================================================================================================================

public class AuthenticationTests(ShipmentApiFactory factory) : IntegrationTestBase(factory)
{
    [Fact]
    public async Task Health_AppStartedAndDatabaseMigrated_Returns200()
    {
        // If this fails, look at it first: every other test depends on the app booting.
        var response = await Anonymous().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ListShipments_NoToken_Returns401()
    {
        var response = await Anonymous().GetAsync("/api/v1/shipments");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ListShipments_TokenSignedByUnknownKey_Returns401()
    {
        // Same claims, same issuer, but signed with a key the app doesn't trust: a forged token.
        var forged = TestTokens.Create(Guid.NewGuid(), "ADMIN", signWithUntrustedKey: true);

        var response = await ClientWithToken(forged).GetAsync("/api/v1/shipments");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ListShipments_ExpiredToken_Returns401()
    {
        // Program.cs allows 30 s of clock skew, so "expired 5 minutes ago" is safely past it.
        var expired = TestTokens.Create(Guid.NewGuid(), "ADMIN", expires: DateTime.UtcNow.AddMinutes(-5));

        var response = await ClientWithToken(expired).GetAsync("/api/v1/shipments");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ListShipments_ValidToken_Returns200()
    {
        // The positive control: proves the 401s above are about the token, not a broken test setup.
        var response = await AsAdmin().GetAsync("/api/v1/shipments");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task CreateShipment_AsDriver_Returns403FromRoleAttribute()
    {
        // POST /shipments is [Authorize(Roles = "CLIENT,ADMIN")]. The controller method never even runs.
        var response = await AsDriver(Guid.NewGuid()).PostAsJsonAsync("/api/v1/shipments",
            new { recipientEmail = "r@example.com", weightKg = 1 });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Dispatch_AsClient_Returns403()
    {
        var response = await AsClient(Guid.NewGuid()).PostAsJsonAsync($"/api/v1/shipments/{Guid.NewGuid()}/dispatch", new { });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Track_NoToken_IsAllowedAndReturns404ProblemForUnknownNumber()
    {
        // [AllowAnonymous]: no token needed. 404 (not 401) proves we got past authentication into the service.
        var response = await Anonymous().GetAsync("/api/v1/shipments/track/LM-000000000000");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        // Errors follow RFC 7807 "problem details", produced by ApiExceptionHandler.
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Equal("Not found", problem!.Title);
    }
}
