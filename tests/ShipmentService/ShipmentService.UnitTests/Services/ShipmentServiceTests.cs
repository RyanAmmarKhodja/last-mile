using System.Net;
using LastMile.Contracts.Shipment;
using LastMile.Shipments.Core;
using LastMile.Shipments.DTOs;
using LastMile.Shipments.Enums;
using LastMile.Shipments.UnitTests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace LastMile.Shipments.UnitTests.Services;

// =====================================================================================================================
// ShipmentService.CreateAsync — unit tests (a rewrite of the first draft of this file)
// ---------------------------------------------------------------------------------------------------------------------
// HOW TO READ A TEST
//   Every test follows the "Arrange / Act / Assert" (AAA) pattern:
//     Arrange: set up the world (who is calling, what other services answer, what is in the DB)
//     Act:     call ONE method on the SUT
//     Assert:  check the outcome: return value, thrown exception, DB contents, events, calls made
//
// HOW TO NAME A TEST
//   MethodName_Scenario_ExpectedResult. When a test fails in CI, its name alone should tell you what broke.
//

//
// The other use cases (reads, transitions) live in ShipmentServiceReadTests.cs and ShipmentServiceTransitionTests.cs.
// =====================================================================================================================

public class ShipmentServiceCreateAsyncTests : ShipmentServiceTestBase
{
    // ---- Happy paths -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task CreateAsync_ClientWithValidRecipient_PersistsShipmentAndEnqueuesCreatedEvent()
    {
        // Arrange
        var sender = GivenClientProfile(address: "100 Origin Ave");
        var recipient = GivenClientProfile(address: "200 Destination Blvd");
        GivenAccount("dest@example.com", recipient.UserId);
        var actor = TestUsers.Client(sender.UserId);
        var dto = new CreateShipmentDto { RecipientEmail = "dest@example.com", WeightKg = 5.0m, Notes = "Fragile" };

        // Act
        var result = await Sut.CreateAsync(dto, actor, CancellationToken.None);

        // Assert 1: the returned DTO
        Assert.Equal(ShipmentStatus.CREATED, result.Status);
        Assert.StartsWith("LM-", result.TrackingNumber);
        Assert.Equal(sender.Id, result.SenderId);
        Assert.Equal(recipient.Id, result.RecipientId);
        Assert.Equal(5.0m, result.WeightKg);
        var created = Assert.Single(result.History);   // Assert.Single also returns the element: handy!
        Assert.Equal("Fragile", created.Notes);

        // Assert 2: the database. We query it ourselves rather than trusting the returned DTO.
        var saved = await Db.Shipments.Include(s => s.StatusHistory).SingleAsync();
        Assert.Equal(result.Id, saved.Id);
        Assert.Equal("CREATED", saved.CurrentStatus);
        Assert.Single(saved.StatusHistory);

        // Assert 3: the event. NSubstitute's Received(1) = "this method was called exactly once with matching args".
        // Arg.Is<T>(predicate) both selects the generic type (ShipmentCreated) and checks its content.
        Outbox.Received(1).Enqueue(result.Id.ToString(), Arg.Is<ShipmentCreated>(e =>
            e.ShipmentId == result.Id && e.SenderId == sender.Id && e.RecipientId == recipient.Id));
    }

    // [Theory] + [InlineData] = ONE test method run several times with different inputs.
    // Use it when the scenario is the same and only the data changes. Each row shows up as a separate test.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateAsync_BlankAddresses_FallBackToProfileAddresses(string? blank)
    {
        var sender = GivenClientProfile(address: "100 Origin Ave");
        var recipient = GivenClientProfile(address: "200 Destination Blvd");
        GivenAccount("dest@example.com", recipient.UserId);
        var dto = new CreateShipmentDto
        {
            RecipientEmail = "dest@example.com", WeightKg = 1m, OriginAddress = blank, DestinationAddress = blank
        };

        var result = await Sut.CreateAsync(dto, TestUsers.Client(sender.UserId), CancellationToken.None);

        Assert.Equal("100 Origin Ave", result.OriginAddress);
        Assert.Equal("200 Destination Blvd", result.DestinationAddress);
    }

    [Fact]
    public async Task CreateAsync_ExplicitAddresses_OverrideProfileAddresses()
    {
        var sender = GivenClientProfile(address: "profile origin");
        var recipient = GivenClientProfile(address: "profile destination");
        GivenAccount("dest@example.com", recipient.UserId);
        var dto = new CreateShipmentDto
        {
            RecipientEmail = "dest@example.com", WeightKg = 1m,
            OriginAddress = "  Warehouse 7  ", // also checks the trimming done by ShipmentRules
            DestinationAddress = "Front desk"
        };

        var result = await Sut.CreateAsync(dto, TestUsers.Client(sender.UserId), CancellationToken.None);

        Assert.Equal("Warehouse 7", result.OriginAddress);
        Assert.Equal("Front desk", result.DestinationAddress);
    }

    [Fact]
    public async Task CreateAsync_AdminWithClientIds_UsesProfilesByIdAndSkipsEmailLookup()
    {
        var sender = GivenClientProfile();
        var recipient = GivenClientProfile();
        var dto = new CreateShipmentDto { SenderClientId = sender.Id, RecipientClientId = recipient.Id, WeightKg = 2m };

        var result = await Sut.CreateAsync(dto, TestUsers.Admin(), CancellationToken.None);

        Assert.Equal(sender.Id, result.SenderId);
        Assert.Equal(recipient.Id, result.RecipientId);
        // Verifying an INTERACTION: with a recipient id, the email lookup on AuthService must not happen.
        Assert.Empty(AuthApi.Requests);
    }

    // ---- Validation and business-rule failures ------------------------------------------------------------------------
    // For failures, check three things: the right exception type, that NOTHING was saved, and that NO event went out.
    // A service that throws but already wrote half its data is a real bug these assertions catch.

    [Fact]
    public async Task CreateAsync_ClientProvidesSenderClientId_ThrowsValidationBeforeCallingAnyService()
    {
        var dto = new CreateShipmentDto { SenderClientId = Guid.NewGuid(), RecipientEmail = "r@example.com", WeightKg = 2.5m };

        // Assert.ThrowsAsync runs the lambda, fails the test if no exception (or another type) is thrown,
        // and returns the exception so we can inspect it.
        await Assert.ThrowsAsync<DomainValidationException>(
            () => Sut.CreateAsync(dto, TestUsers.Client(Guid.NewGuid()), CancellationToken.None));

        Assert.Empty(ProfileApi.Requests);
        Assert.Empty(AuthApi.Requests);
        await AssertNothingWasCreated();
    }

    [Fact]
    public async Task CreateAsync_AdminWithoutSenderClientId_ThrowsValidation()
    {
        var dto = new CreateShipmentDto { RecipientEmail = "r@example.com", WeightKg = 1m };

        var ex = await Assert.ThrowsAsync<DomainValidationException>(
            () => Sut.CreateAsync(dto, TestUsers.Admin(), CancellationToken.None));

        Assert.Contains("senderClientId", ex.Message);
        await AssertNothingWasCreated();
    }

    [Fact]
    public async Task CreateAsync_ClientWithoutProfile_ThrowsNotFound()
    {
        // No GivenClientProfile: the fake ProfileService answers 404, which ProfileClient turns into null.
        var dto = new CreateShipmentDto { RecipientEmail = "r@example.com", WeightKg = 1m };

        await Assert.ThrowsAsync<NotFoundException>(
            () => Sut.CreateAsync(dto, TestUsers.Client(Guid.NewGuid()), CancellationToken.None));

        await AssertNothingWasCreated();
    }

    [Fact]
    public async Task CreateAsync_SuspendedSender_ThrowsConflictNamingTheStatus()
    {
        var sender = GivenClientProfile(status: "SUSPENDED");
        var dto = new CreateShipmentDto { RecipientEmail = "r@example.com", WeightKg = 1m };

        var ex = await Assert.ThrowsAsync<ConflictException>(
            () => Sut.CreateAsync(dto, TestUsers.Client(sender.UserId), CancellationToken.None));

        Assert.Contains("SUSPENDED", ex.Message);
        Assert.Empty(AuthApi.Requests); // it stopped before even looking up the recipient
        await AssertNothingWasCreated();
    }

    [Fact]
    public async Task CreateAsync_RecipientEmailHasNoAccount_ThrowsNotFound()
    {
        var sender = GivenClientProfile();
        var dto = new CreateShipmentDto { RecipientEmail = "nobody@example.com", WeightKg = 1m };

        await Assert.ThrowsAsync<NotFoundException>(
            () => Sut.CreateAsync(dto, TestUsers.Client(sender.UserId), CancellationToken.None));

        await AssertNothingWasCreated();
    }

    [Theory]
    [InlineData("DRIVER", true)]  // wrong role
    [InlineData("ADMIN", true)]   // wrong role
    [InlineData("CLIENT", false)] // right role, but the account is disabled
    public async Task CreateAsync_RecipientAccountNotAnActiveClient_ThrowsConflict(string role, bool isActive)
    {
        var sender = GivenClientProfile();
        GivenAccount("r@example.com", Guid.NewGuid(), role, isActive);
        var dto = new CreateShipmentDto { RecipientEmail = "r@example.com", WeightKg = 1m };

        await Assert.ThrowsAsync<ConflictException>(
            () => Sut.CreateAsync(dto, TestUsers.Client(sender.UserId), CancellationToken.None));

        await AssertNothingWasCreated();
    }

    [Fact]
    public async Task CreateAsync_ClientShipsToThemselves_ThrowsValidation()
    {
        // The rule lives in the domain (Shipment.Create), but the service must let it surface unchanged.
        var me = GivenClientProfile();
        GivenAccount("me@example.com", me.UserId);
        var dto = new CreateShipmentDto { RecipientEmail = "me@example.com", WeightKg = 1m };

        await Assert.ThrowsAsync<DomainValidationException>(
            () => Sut.CreateAsync(dto, TestUsers.Client(me.UserId), CancellationToken.None));

        await AssertNothingWasCreated();
    }

    [Fact]
    public async Task CreateAsync_ProfileServiceDown_ThrowsDependencyUnavailable()
    {
        // Simulating an outage is trivial with a fake, and very hard with the real service. That's a big win of
        // unit tests: you can reach error branches on demand.
        var userId = Guid.NewGuid();
        ProfileApi.RespondStatus($"api/v1/profiles/clients/by-user/{userId}", HttpStatusCode.InternalServerError);
        var dto = new CreateShipmentDto { RecipientEmail = "r@example.com", WeightKg = 1m };

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Sut.CreateAsync(dto, TestUsers.Client(userId), CancellationToken.None));

        Assert.Equal("ProfileService", ex.Service);
        await AssertNothingWasCreated();
    }

    // A small custom assertion: repeated checks get a name, which makes tests read like a specification.
    private async Task AssertNothingWasCreated()
    {
        Assert.Equal(0, await Db.Shipments.CountAsync());
        // "The outbox was never touched." Careful: the tempting
        //     Outbox.DidNotReceiveWithAnyArgs().Enqueue<object>(default!, default!);
        // is a TRAP: NSubstitute matches generic methods by their exact type argument, so a call to
        // Enqueue<ShipmentCreated> would NOT count, and the assertion could never fail. A test that can't fail is
        // worthless. ReceivedCalls() lists every call of any kind, so it's the safe check here.
        Assert.Empty(Outbox.ReceivedCalls());
    }
}
