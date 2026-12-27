using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LastMile.Profile.DTOs;
using LastMile.Profile.Enums;
using LastMile.Profile.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace LastMile.Profile.IntegrationTests.Api;

// =====================================================================================================================
// CLIENT PROFILES OVER HTTP
// ---------------------------------------------------------------------------------------------------------------------
// The rules (owner, conflict, no-op...) are covered by the unit tests and not repeated here. Each test below checks
// something only the complete application shows: status codes and headers, JSON, model validation, the outbox row, real
// SQL (ILIKE), and what two simultaneous requests do.
// =====================================================================================================================

public class ClientProfilesTests(ProfileApiFactory factory) : ProfileIntegrationTest(factory)
{
    private const string Me = "/api/v1/profiles/clients/me";

    [Fact]
    public async Task PutMe_FirstTime_Returns201_WithALocationThatWorks()
    {
        var http = AsClient(Guid.NewGuid());

        var response = await http.PutAsJsonAsync(Me, Body());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        // 201 promises "here is the new thing's address", so follow it: a wrong route name would break only this.
        var profile = await http.GetAsync(response.Headers.Location).ReadAsync<ClientProfileDto>();
        Assert.Equal(("Jane", ProfileStatus.ACTIVE), (profile.FirstName, profile.Status));
    }

    [Fact]
    public async Task PutMe_SecondTime_Returns200()
    {
        var http = AsClient(Guid.NewGuid());
        await http.PutAsJsonAsync(Me, Body());

        Assert.Equal(HttpStatusCode.OK, (await http.PutAsJsonAsync(Me, Body(firstName: "Janet"))).StatusCode);
    }

    [Fact]
    public async Task PutMe_WritesTheEventInTheOutbox()
    {
        var http = AsClient(Guid.NewGuid());
        http.DefaultRequestHeaders.Add("X-Request-Id", "req-42");

        var profile = await http.PutAsJsonAsync(Me, Body()).ReadAsync<ClientProfileDto>();

        var row = Assert.Single(await OutboxRows());
        Assert.Equal(("profile.client.v1", "ClientCreated", profile.Id.ToString()), (row.Topic, row.EventType, row.MessageKey));
        Assert.Equal("req-42", row.CorrelationId); // lets you follow one user action through every service's logs
        using var json = JsonDocument.Parse(row.Payload);
        Assert.Equal("profile-service", json.RootElement.GetProperty("source").GetString());
        Assert.Equal(profile.Id, json.RootElement.GetProperty("data").GetProperty("clientId").GetGuid());
    }

    [Fact]
    public async Task PutMe_MissingAddress_Returns400_NamingTheField_AndSavesNothing()
    {
        var response = await AsClient(Guid.NewGuid()).PutAsJsonAsync(Me, Body(address: null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("Address", out _)); // the portal highlights this field
        Assert.Equal(0, await Factory.WithDb(db => db.Clients.CountAsync()));
    }

    [Fact]
    public async Task PutMe_TwoRequestsAtOnce_NeverCreateTwoProfiles()
    {
        // A double click. Both requests can look, find no profile, and both try to insert one. C# can't prevent that;
        // the unique index on user_id does, and ApiExceptionHandler turns the database error into a clean 409.
        var userId = Guid.NewGuid();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => AsClient(userId).PutAsJsonAsync(Me, Body())));

        // Which request wins, and how many arrive late enough to update instead (200), changes from run to run. So we only
        // assert what must ALWAYS hold. Asserting more would make a flaky test.
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(responses, r => Assert.Contains(r.StatusCode,
            new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.Conflict })); // never a 500
        Assert.Equal(1, await Factory.WithDb(db => db.Clients.CountAsync()));
        Assert.Single(await OutboxRows()); // the losers' events were rolled back together with their rows
    }

    [Fact]
    public async Task AdminPut_DeletedProfile_Returns409()
    {
        var deleted = await GivenClient(status: ProfileStatus.DELETED);

        var response = await AsAdmin().PutAsJsonAsync($"/api/v1/profiles/clients/{deleted.Id}", Body());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Get_SomeoneElsesProfile_Returns403()
    {
        var profile = await GivenClient();

        var response = await AsClient(Guid.NewGuid()).GetAsync($"/api/v1/profiles/clients/{profile.Id}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---- Search: real SQL, which the unit tests could not run -------------------------------------------------------------

    [Theory]
    [InlineData("JANE", "Doe")]   // first name, any case
    [InlineData("smi", "Smith")]  // part of the last name
    [InlineData("globex", "Smith")] // company
    public async Task List_Search_IgnoresCaseAndLooksInSeveralColumns(string search, string expectedLastName)
    {
        await GivenClient("Jane", "Doe", "Acme");
        await GivenClient("Bob", "Smith", "Globex");
        await GivenClient("Nobody", "Else", company: null);

        var page = await AsAdmin().GetAsync($"/api/v1/profiles/clients?search={search}")
            .ReadAsync<PagedResultDto<ClientProfileDto>>();

        Assert.Equal(expectedLastName, Assert.Single(page.Items).LastName);
    }

    // ---- Two bugs these tests found -----------------------------------------------------------------------------------
    // They describe the CORRECT behaviour, and they fail today. Skip keeps the build green while the reason stays visible in
    // every test run ("Skipped: 2"), unlike a commented-out test, which everybody forgets. Once the service is
    // fixed, delete the Skip: the test then guards the fix forever.

    // REGRESSION TEST: this test found a real bug (see the README). It was skipped until the service was fixed.
    [Theory]
    [InlineData("100%")]
    [InlineData("a_b")]
    public async Task List_Search_TreatsWildcardsAsNormalCharacters(string company)
    {
        // In SQL, LIKE uses % for "anything" and _ for "any character". If the service forgot to escape them, searching
        // for "100%" would also find "1000 Bikes" and "a_b" would also find "axb".
        await GivenClient(lastName: "Match", company: company);
        await GivenClient(lastName: "Decoy", company: "1000 Bikes axb");

        var page = await AsAdmin().GetAsync($"/api/v1/profiles/clients?search={Uri.EscapeDataString(company)}")
            .ReadAsync<PagedResultDto<ClientProfileDto>>();

        Assert.Equal("Match", Assert.Single(page.Items).LastName);
    }

    // REGRESSION TEST: this test found a real bug (see the README). It was skipped until the service was fixed.
    [Fact]
    public async Task List_AbsurdPageNumber_ReturnsAnEmptyPage_NotA500()
    {
        var response = await AsAdmin().GetAsync("/api/v1/profiles/clients?page=30000000&pageSize=100");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task List_StatusFilter_IsReadFromTheQueryString()
    {
        await GivenClient(lastName: "Active");
        await GivenClient(lastName: "Gone", status: ProfileStatus.DELETED);

        var page = await AsAdmin().GetAsync("/api/v1/profiles/clients?status=DELETED")
            .ReadAsync<PagedResultDto<ClientProfileDto>>();

        Assert.Equal("Gone", Assert.Single(page.Items).LastName);
    }

    // ---- Admin profiles: the same HTTP wiring, once ---------------------------------------------------------------------

    [Fact]
    public async Task Admins_PutMe_ThenGetMe()
    {
        var http = AsAdmin(Guid.NewGuid());

        var put = await http.PutAsJsonAsync("/api/v1/profiles/admins/me", new { firstName = "Sam", lastName = "Admin" });
        var me = await http.GetAsync("/api/v1/profiles/admins/me").ReadAsync<AdminProfileDto>();

        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        Assert.Equal("Sam", me.FirstName);
        Assert.Empty(await OutboxRows()); // admin profiles publish nothing
    }
}
