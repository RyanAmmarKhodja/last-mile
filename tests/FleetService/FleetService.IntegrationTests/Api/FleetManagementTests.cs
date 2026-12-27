using System.Net;
using System.Net.Http.Json;
using LastMile.Fleet.DTOs;
using LastMile.Fleet.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace LastMile.Fleet.IntegrationTests.Api;

public class FleetManagementTests(FleetApiFactory factory) : FleetIntegrationTest(factory)
{
    // ---- The whole story, once -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task HiringADriver_UntilTheirFirstShift()
    {
        // One long "happy path" test is worth having: it proves the steps fit together. Only one, though. When it fails it
        // doesn't say precisely what broke; that's the job of the small tests.
        var userId = Guid.NewGuid();
        var me = AsDriver(userId);

        var created = await me.PutAsJsonAsync($"{Drivers}/me", DriverBody("dz-123"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var driver = await me.GetAsync(created.Headers.Location).ReadAsync<DriverDto>();
        Assert.Equal("DZ-123", driver.LicenseNumber);

        // No vehicle yet, so no shift.
        Assert.Equal(HttpStatusCode.Conflict, (await SetAvailable(me, true)).StatusCode);

        var vehicle = await GivenVehicle();
        Assert.Equal(HttpStatusCode.OK, (await Assign(vehicle.Id, driver.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SetAvailable(me, true)).StatusCode);

        // What ShipmentService asks for at dispatch, with its own kind of token.
        var seenByShipmentService = await Factory.CreateClient().WithToken(TestTokens.Service("fleet-service", "fleet:read"))
            .GetAsync($"{Drivers}/{driver.Id}").ReadAsync<DriverDto>();
        Assert.True(seenByShipmentService.IsAvailable);
        Assert.Equal((vehicle.Id, 650m), (seenByShipmentService.Vehicle!.Id, seenByShipmentService.Vehicle.CapacityKg));

        Assert.Equal(["DriverCreated", "VehicleCreated", "VehicleAssigned", "DriverAvailabilityChanged"], await PublishedTypes());
    }

    [Fact]
    public async Task RetiringAVehicle_IsSavedOnBothSides()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        var response = await AsAdmin().PutAsJsonAsync($"{Vehicles}/{vehicle.Id}/status", new { isActive = false });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await ReadDriver(driver.Id);
        Assert.False(after.IsAvailable);
        Assert.Null(after.Vehicle);
    }

    // ---- Validation ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Availability_EmptyBody_Returns400_InsteadOfEndingTheShift()
    {
        // A non-nullable bool would silently become `false` when the field is missing, and the driver would be
        // off shift because of a typo in the client. That's why the DTO uses `bool?` + [Required].
        var (driver, _) = await GivenDriverOnShift();

        var response = await AsDriver(driver.UserId).PutAsJsonAsync($"{Drivers}/me/availability", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadDriver(driver.Id)).IsAvailable);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100_001)]
    public async Task CreateVehicle_CapacityOutOfRange_Returns400(int capacityKg)
    {
        var response = await AsAdmin().PostAsJsonAsync(Vehicles, new { licensePlate = "X-1", model = "Kangoo", capacityKg });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateVehicle_PlateTaken_Returns409()
    {
        await GivenVehicle("DEMO-001");

        var response = await AsAdmin().PostAsJsonAsync(Vehicles, new { licensePlate = " demo-001", model = "Kangoo", capacityKg = 1 });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    // ---- Races: where the database has the last word ---------------------------------------------------------------------------------------
    // The service checks "does this driver already have a vehicle?" and THEN saves. Two requests at the same moment can both
    // pass the check before either one saves. No C# `if` can prevent that; only the unique indexes can.

    [Fact]
    public async Task TwoVehiclesToOneDriver_AtTheSameTime_OnlyOneSucceeds()
    {
        var driver = await GivenDriver();
        var first = await GivenVehicle();
        var second = await GivenVehicle();

        var responses = await Task.WhenAll(Assign(first.Id, driver.Id), Assign(second.Id, driver.Id));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode).Order());
        Assert.Equal(1, await Factory.WithDb(db => db.Vehicles.CountAsync(v => v.AssignedDriverId == driver.Id)));
    }

    [Fact]
    public async Task SameLicense_RegisteredAtTheSameTime_OnlyOneSucceeds()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            AsDriver(Guid.NewGuid()).PutAsJsonAsync($"{Drivers}/me", DriverBody("SAME-1"))));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict)); // and not 500
    }

    // ---- Lists and search -----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ListDrivers_AvailableFilter_WhatTheDispatcherUses()
    {
        var (onShift, _) = await GivenDriverOnShift();
        await GivenDriver();

        var page = await AsAdmin().GetAsync($"{Drivers}?available=true").ReadAsync<PagedResultDto<DriverDto>>();

        Assert.Equal(onShift.Id, Assert.Single(page.Items).Id);
    }

    [Fact]
    public async Task Search_FindsPartOfALicenseOrAModel_IgnoringCase()
    {
        await GivenDriver(license: "DZ-777", lastName: "Found");
        await GivenDriver(license: "FR-111");
        await GivenVehicle(model: "Peugeot Partner");
        await GivenVehicle(model: "Kangoo");

        var drivers = await AsAdmin().GetAsync($"{Drivers}?search=dz-7").ReadAsync<PagedResultDto<DriverDto>>();
        var vehicles = await AsAdmin().GetAsync($"{Vehicles}?search=partner").ReadAsync<PagedResultDto<VehicleDto>>();

        Assert.Equal("Found", Assert.Single(drivers.Items).LastName);
        Assert.Equal("Peugeot Partner", Assert.Single(vehicles.Items).Model);
    }

    // REGRESSION TEST: this test found a real bug (see the README). It was skipped until the service was fixed.
    [Fact]
    public async Task Search_TreatsWildcardsAsNormalCharacters()
    {
        await GivenVehicle("AB_1");
        await GivenVehicle("ABX1");

        var page = await AsAdmin().GetAsync($"{Vehicles}?search=B_1").ReadAsync<PagedResultDto<VehicleDto>>();

        Assert.Equal("AB_1", Assert.Single(page.Items).LicensePlate);
    }

    // REGRESSION TEST: this test found a real bug (see the README). It was skipped until the service was fixed.
    [Fact]
    public async Task List_AbsurdPageNumber_ReturnsAnEmptyPage_NotA500() =>
        Assert.Equal(HttpStatusCode.OK, (await AsAdmin().GetAsync($"{Vehicles}?page=30000000&pageSize=100")).StatusCode);

    private static Task<HttpResponseMessage> SetAvailable(HttpClient driver, bool isAvailable) =>
        driver.PutAsJsonAsync($"{Drivers}/me/availability", new { isAvailable });
}
