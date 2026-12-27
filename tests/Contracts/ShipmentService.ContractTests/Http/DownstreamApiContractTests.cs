using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using LastMile.Shipments.Enums;
using LastMile.Shipments.Services.Clients;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using AuthDtos = LastMile.Auth.DTOs;
using AuthEnums = LastMile.Auth.Enums;
using FleetDtos = LastMile.Fleet.DTOs;
using FleetEnums = LastMile.Fleet.Enums;
using ProfileDtos = LastMile.Profile.DTOs;
using ProfileEnums = LastMile.Profile.Enums;

namespace LastMile.Shipments.ContractTests.Http;

// =====================================================================================================================
// CONSUMER CONTRACT: the HTTP APIs ShipmentService CALLS (AuthService, ProfileService, FleetService)
// ---------------------------------------------------------------------------------------------------------------------
// Here the roles flip: ShipmentService is the CONSUMER. It doesn't share C# types with those services. It keeps its
// OWN small read models (Services/Clients/RemoteModels.cs: UserLookup, ClientProfile, FleetDriver) and only declares
// the fields it needs. That's deliberate decoupling, and it's also exactly where silent drift happens:
//
//   ProfileService renames "address" → "streetAddress"    → ShipmentService gets Address = null
//   ProfileService renames enum ACTIVE → ENABLED           → every sender looks inactive: all creations fail with 409
//   FleetService moves GET drivers/{id} to drivers/by-id/{id} → 404 → "Driver not found"
//
// Each service's own tests stay green in all three cases. Only a test that looks at BOTH sides notices.
//
// How we check both sides without running anything: this project references the provider projects, so we
//   1. build the provider's REAL response DTO (e.g. ProfileService's ClientProfileDto),
//   2. serialize it with the provider's JSON settings,
//   3. deserialize it into ShipmentService's read model with ShipmentService's settings,
//   4. assert every field ShipmentService uses arrived intact.
// And we check, by reflection over the provider's controllers, that the URLs ShipmentService calls still exist.
//
// LIMITATION, stated honestly: step 2 copies the providers' JSON settings (Web defaults + enums as strings, from
// their Program.cs) rather than reading them from the running app. If a provider changed its Program.cs JSON
// options, this test wouldn't notice. Pact-style provider verification against a RUNNING provider would catch it,
// at the cost of starting each provider (and its database) in CI.
// =====================================================================================================================

public class DownstreamApiContractTests
{
    // What AuthService/ProfileService/FleetService use: AddControllers().AddJsonOptions(... JsonStringEnumConverter)
    private static readonly JsonSerializerOptions ProviderJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // What ShipmentService's RemoteCall uses to read responses (Services/Clients/RemoteCall.cs).
    private static readonly JsonSerializerOptions ConsumerJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static TConsumer RoundTrip<TProvider, TConsumer>(TProvider providerResponse) =>
        JsonSerializer.Deserialize<TConsumer>(JsonSerializer.Serialize(providerResponse, ProviderJson), ConsumerJson)!;

    // ---- ProfileService: GET api/v1/profiles/clients/{id} and /by-user/{userId} ----------------------------------------

    [Fact]
    public void ProfileService_ClientProfileDto_CanBeReadAsShipmentServiceClientProfile()
    {
        var provided = new ProfileDtos.ClientProfileDto(Guid.NewGuid(), Guid.NewGuid(), "Ada", "Lovelace", "Analytical Ltd",
            "+44 20 0000 0000", "12 Engine St", ProfileEnums.ProfileStatus.ACTIVE, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var consumed = RoundTrip<ProfileDtos.ClientProfileDto, ClientProfile>(provided);

        Assert.Equal(provided.Id, consumed.Id);
        Assert.Equal(provided.UserId, consumed.UserId);
        Assert.Equal(provided.Address, consumed.Address); // the default origin/destination of a shipment
        Assert.True(consumed.IsActive);                   // depends on the enum being sent as the string "ACTIVE"
    }

    [Fact]
    public void ProfileService_StatusEnum_StillHasTheValueShipmentServiceChecks()
    {
        // ShipmentService compares strings: ClientProfile.IsActive => Status == "ACTIVE".
        // Renaming the provider's enum member would compile fine on both sides and break every shipment creation.
        Assert.Contains("ACTIVE", Enum.GetNames<ProfileEnums.ProfileStatus>());
    }

    // ---- AuthService: GET api/v1/users/lookup?email= -----------------------------------------------------------------

    [Fact]
    public void AuthService_UserLookupDto_CanBeReadAsShipmentServiceUserLookup()
    {
        var provided = new AuthDtos.UserLookupDto(Guid.NewGuid(), AuthEnums.UserRole.CLIENT, IsActive: true);

        var consumed = RoundTrip<AuthDtos.UserLookupDto, UserLookup>(provided);

        Assert.Equal(provided.Id, consumed.Id);
        Assert.True(consumed.IsActive);
        Assert.Equal(Roles.Client, consumed.Role); // ShipmentService's "CLIENT" == AuthService's enum name
    }

    [Fact]
    public void AuthService_RoleNames_MatchShipmentServiceRoleConstants()
    {
        // ShipmentService keeps roles as string constants (Enums/Roles.cs); AuthService defines them as an enum.
        // They're also the "role" claim in JWTs, so a mismatch would break authorization too.
        var authRoles = Enum.GetNames<AuthEnums.UserRole>();
        Assert.Contains(Roles.Admin, authRoles);
        Assert.Contains(Roles.Driver, authRoles);
        Assert.Contains(Roles.Client, authRoles);
    }

    // ---- FleetService: GET api/v1/fleet/drivers/{id} and ?available=true&pageSize=100 --------------------------------

    [Fact]
    public void FleetService_DriverDto_CanBeReadAsShipmentServiceFleetDriver()
    {
        var vehicle = new FleetDtos.VehicleSummaryDto(Guid.NewGuid(), "AB-123-CD", "Van", 750.5m);
        var provided = new FleetDtos.DriverDto(Guid.NewGuid(), Guid.NewGuid(), "Grace", "Hopper", "LIC-1", "+1 555",
            IsAvailable: true, FleetEnums.DriverStatus.ACTIVE, vehicle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var consumed = RoundTrip<FleetDtos.DriverDto, FleetDriver>(provided);

        Assert.Equal(provided.Id, consumed.Id);
        Assert.Equal(provided.UserId, consumed.UserId);
        Assert.True(consumed.IsAvailable);
        Assert.True(consumed.IsActive);
        Assert.NotNull(consumed.Vehicle);
        Assert.Equal(vehicle.Id, consumed.Vehicle.Id);
        Assert.Equal(750.5m, consumed.Vehicle.CapacityKg); // dispatch picks the smallest vehicle that fits
    }

    [Fact]
    public void FleetService_DriverPage_CanBeReadAsShipmentServiceRemotePage()
    {
        var driver = new FleetDtos.DriverDto(Guid.NewGuid(), Guid.NewGuid(), "A", "B", "L", "P", true,
            FleetEnums.DriverStatus.ACTIVE, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var provided = new FleetDtos.PagedResultDto<FleetDtos.DriverDto>([driver], Page: 1, PageSize: 100, TotalCount: 1);

        var consumed = RoundTrip<FleetDtos.PagedResultDto<FleetDtos.DriverDto>, RemotePage<FleetDriver>>(provided);

        Assert.Equal(driver.Id, Assert.Single(consumed.Items).Id);
        Assert.Null(consumed.Items[0].Vehicle); // a driver without a vehicle must stay representable
    }

    [Fact]
    public void FleetService_DriverStatusEnum_StillHasActive()
    {
        Assert.Contains("ACTIVE", Enum.GetNames<FleetEnums.DriverStatus>());
    }

    // ---- The URLs themselves are part of the contract -----------------------------------------------------------------

    /// <summary>Every request ShipmentService's clients make (Services/Clients/*.cs) and who must serve it.</summary>
    public static TheoryData<string, string, string> CalledEndpoints() => new()
    {
        // provider assembly, HTTP method, path template ({} = a route parameter)
        { "AuthService",    "GET",  "api/v1/users/lookup" },
        { "AuthService",    "POST", "api/v1/auth/m2m/token" },
        { "ProfileService", "GET",  "api/v1/profiles/clients/{}" },
        { "ProfileService", "GET",  "api/v1/profiles/clients/by-user/{}" },
        { "FleetService",   "GET",  "api/v1/fleet/drivers/{}" },
        { "FleetService",   "GET",  "api/v1/fleet/drivers" },
    };

    [Theory]
    [MemberData(nameof(CalledEndpoints))]
    public void ProviderStillServes_EndpointShipmentServiceCalls(string provider, string method, string path)
    {
        var routes = RoutesOf(Assembly.Load(provider));

        Assert.True(routes.Contains($"{method} {path}"),
            $"ShipmentService calls {method} {path}, but {provider} doesn't serve it anymore. Known routes:\n  " +
            string.Join("\n  ", routes.Order()));
    }

    [Fact]
    public void FleetService_DriverList_StillAcceptsTheQueryParametersShipmentServiceSends()
    {
        // FleetClient calls ?available=true&pageSize=100. Renaming a query parameter makes the provider silently
        // ignore it: no error, just ALL drivers (busy ones included) and the default page size.
        var list = typeof(FleetDtos.DriverDto).Assembly.GetTypes()
            .Where(t => t.Name == "DriversController")
            .SelectMany(t => t.GetMethods())
            .Single(m => m.GetCustomAttribute<HttpGetAttribute>() is { Template: null });

        var queryParameters = list.GetParameters().Select(p => p.Name).ToList();
        Assert.Contains("available", queryParameters);
        Assert.Contains("pageSize", queryParameters);
    }

    /// <summary>"GET api/v1/fleet/drivers/{}" for every action of every controller, built from the route attributes.</summary>
    private static HashSet<string> RoutesOf(Assembly assembly)
    {
        var routes = new HashSet<string>();
        foreach (var controller in assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(ControllerBase))))
        {
            var prefix = controller.GetCustomAttribute<RouteAttribute>()?.Template ?? "";
            foreach (var action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            foreach (var http in action.GetCustomAttributes<HttpMethodAttribute>())
            foreach (var verb in http.HttpMethods)
            {
                var template = string.IsNullOrEmpty(http.Template) ? prefix : $"{prefix}/{http.Template}";
                // {id:guid} and {userId:guid} → {}: parameter names and constraints aren't visible to the caller.
                routes.Add($"{verb} {System.Text.RegularExpressions.Regex.Replace(template, "{[^}]+}", "{}")}");
            }
        }
        return routes;
    }
}
