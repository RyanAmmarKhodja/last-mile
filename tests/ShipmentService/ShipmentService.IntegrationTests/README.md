# ShipmentService integration tests

Unit tests answer *"is the logic right?"*. Integration tests answer *"does it still work once the pieces are
plugged together?"* That means the real `Program.cs`, a real HTTP pipeline, a real PostgreSQL and real HTTP calls
to other services.

## Running them

**You need Docker running.** That's the only requirement. You don't need docker-compose, and nothing has to be on
port 5436.

```bash
# from the repo root
dotnet test tests/ShipmentService/ShipmentService.IntegrationTests

# one class, or one test
dotnet test tests/ShipmentService/ShipmentService.IntegrationTests --filter "FullyQualifiedName~DatabaseSchemaTests"
dotnet test tests/ShipmentService/ShipmentService.IntegrationTests --filter "FullyQualifiedName~HappyPath"

# unit tests only (fast, no Docker): run the other project
dotnet test tests/ShipmentService/ShipmentService.UnitTests
```

The first run downloads the `postgres:16-alpine` image, and later runs reuse it. A full run takes about 5 seconds
plus about 3 seconds for the container to start. If Docker isn't running, every test fails at startup with a
Testcontainers/Docker error. That's the first thing to check.

You may notice an extra container named `testcontainers-ryuk-…` while tests run. It's a "reaper" that deletes the
test containers even if the test run crashes.

## What happens when you press "run"

```
dotnet test
   │
   ├─ 1. xUnit sees [Collection("ShipmentApi")] → creates ONE ShipmentApiFactory for all test classes
   │      ShipmentApiFactory.InitializeAsync():
   │        ├─ Testcontainers starts postgres:16-alpine on a random free port
   │        ├─ WireMock starts an HTTP stub server on another random port
   │        └─ WebApplicationFactory runs the REAL Program.cs, with overrides:
   │              • connection string  → the test container
   │              • Auth/Profile/Fleet URLs → WireMock
   │              • JWT signing key    → our test key (TestTokens)
   │              • OutboxRelay (Kafka) → removed
   │           Program.cs applies the EF migrations → real schema in the container
   │
   ├─ 2. For EACH test:
   │      IntegrationTestBase.InitializeAsync() → factory.ResetAsync():
   │        ├─ TRUNCATE shipments, shipment_status, outbox   (clean data, same schema)
   │        └─ WireMock.Reset() + re-stub the M2M token endpoint
   │      the test: Arrange (stubs, tokens) → Act (HTTP call) → Assert (response, DB, outbox, WireMock log)
   │
   └─ 3. After the last test: app stopped, WireMock stopped, container deleted
```

Tests in one collection run **one at a time**, which is why truncating between tests is safe.

## What's real and what's faked

| Piece                            | In integration tests                    | In unit tests                 |
|----------------------------------|-----------------------------------------|-------------------------------|
| `ShipmentService` logic          | real                                    | real                          |
| Program.cs: DI, middleware, JSON | **real**                                | not involved                  |
| Routing, model validation, `[Authorize]` | **real**                        | not involved                  |
| JWT validation                   | **real** (test-signed tokens)           | hand-built `ClaimsPrincipal`  |
| Database                         | **real PostgreSQL 16**                  | EF InMemory                   |
| Migrations, constraints, indexes | **real**                                | ignored                       |
| Auth/Profile/Fleet services      | WireMock over **real HTTP**             | fake `HttpMessageHandler`     |
| HttpClient timeouts, M2M token header | **real**                           | not involved                  |
| Outbox row                       | **real row in Postgres**                | NSubstitute mock              |
| Kafka                            | not involved (relay removed)            | not involved                  |

Why leave Kafka out? With the **outbox pattern**, ShipmentService's job is done once the event row is committed in
the same transaction as the shipment. Moving rows to Kafka is `OutboxRelay`'s job, in `shared/LastMile.Messaging`,
and should be tested there. Checking the outbox table gives us everything ShipmentService is responsible for,
without needing a Kafka broker.

## The files

```
ShipmentService.IntegrationTests/
├── Infrastructure/
│   ├── ShipmentApiFactory.cs     boots the app + Postgres container + WireMock; ResetAsync between tests
│   ├── IntegrationTestBase.cs    collection definition, per-test reset, HTTP clients per role, DB helpers
│   ├── TestTokens.cs             signs real JWTs (client/driver/admin, expired, forged)
│   └── DownstreamStubs.cs        WireMock stubs: profiles, account lookup, drivers, outages, slow responses
├── Api/
│   ├── AuthenticationTests.cs    startup/health, 401 vs 403, role attributes, anonymous tracking
│   ├── CreateShipmentTests.cs    POST /shipments: 201+Location, DB row, outbox event, M2M header,
│   │                             400 validation, 409 mapping, 503 on outage and on timeout
│   └── ShipmentLifecycleTests.cs create → dispatch → pickup → deliver; ownership; cancel;
│                                 the concurrent-dispatch race
└── Database/
    └── DatabaseSchemaTests.cs    migrations applied and up to date, unique/partial index, check constraints
```

## Things worth noticing (the "why" behind these tests)

1. **Spend integration tests on wiring, not on logic.** The unit tests already cover every business rule of
   `CreateAsync`, so the integration tests don't repeat them. Each one checks something only the full stack can show:
   a status code, a header, a constraint, a timeout. This is the *testing pyramid*: many fast unit tests, fewer
   slow integration tests.

2. **Assert on more than the response.** A 201 doesn't prove anything was saved. Tests also read the database with a
   fresh `DbContext` (`WithDb`), read the outbox (`OutboxRows`), and inspect what WireMock received
   (`Factory.Downstream.LogEntries`).

3. **`Dispatch_TwoShipmentsToSameDriverConcurrently_ExactlyOneSucceeds`** is the clearest example of why these
   tests exist. The C# "is this driver busy?" check has a race: two requests can both pass it. The real guarantee is
   the Postgres index `ux_shipments_driver_active`. Experiment: when the C# check was switched off on purpose, this
   test still passed, because the database rejected the second dispatch and `ApiExceptionHandler` turned the error
   into 409. With EF InMemory, the second dispatch would have been accepted.

4. **Test the "allowed" side of a rule too.** `UniqueDriverIndex_IsPartial_FinishedShipmentsDoNotCount` checks that
   a driver with delivered shipments can still be dispatched. An index without the `WHERE` filter would pass the
   "rejected" test and break production.

5. **`Migrations_MatchTheModel_...`** fails if someone changes `ShipmentDbContext` without running
   `dotnet ef migrations add`. That mistake is otherwise only discovered at deploy time.

6. **A failing test isn't always a bug in the app.** While these tests were being written, the outbox test failed
   because it looked for `payload` in the event JSON while the envelope actually uses `data`
   (`shared/LastMile.Contracts/EventEnvelope.cs`). The test was wrong and got fixed. When a test fails, read the
   error and decide which side is wrong before changing anything.

## Adding a test

1. Put it in the file for its area, or create a new class that inherits `IntegrationTestBase` and passes the
   factory through: `public class MyTests(ShipmentApiFactory factory) : IntegrationTestBase(factory)`. The
   `[Collection]` is inherited, so it shares the app and runs sequentially.
2. Arrange with `GivenSenderAndRecipient()`, `GivenCreatedShipment()`, `DownstreamStubs.*`, and pick the caller
   with `AsClient` / `AsDriver` / `AsAdmin` / `Anonymous`.
3. Act with a real HTTP call.
4. Assert on the response **and** on what was committed.
5. Ask yourself: *"Could a unit test check this?"* If yes, write a unit test instead.
