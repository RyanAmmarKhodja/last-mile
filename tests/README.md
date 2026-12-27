# Tests

How the test workspace is laid out, how it connects to the services, and how to run the tests.

## How the workspace is wired

```
last-mile/
├── LastMile.slnx                      ← solution: lists the service projects AND the test projects
├── ShipmentService/                   ← production code (namespace LastMile.Shipments.*)
│   └── Services/ShipmentService.cs    ← the class under test
└── tests/
    ├── ShipmentService/
    │   ├── ShipmentService.UnitTests/ ← unit tests
    │   │   ├── ShipmentService.UnitTests.csproj   ← ProjectReference → ../../../ShipmentService
    │   │   ├── TestDoubles/           ← fakes shared by the tests (fake HTTP, fake users)
    │   │   ├── Services/              ← tests for the Services/ folder of ShipmentService (mirrors it)
    │   │   └── Core/                  ← (empty) for tests of the domain model in ShipmentService/Core
    │   └── ShipmentService.IntegrationTests/ ← real app + real Postgres (Docker), see its README.md
    ├── Contracts/
    │   └── ShipmentService.ContractTests/ ← contracts with Fleet/Auth/Profile services, see its README.md
    ├── ProfileService/                ← UnitTests + IntegrationTests, see its README.md
    ├── FleetService/                  ← UnitTests + IntegrationTests, see its README.md
    ├── FleetTrackingService/          ← UnitTests + IntegrationTests, see its README.md
    └── LastMile/                      ← helpers shared by several test projects (no tests inside)
        ├── TestKit/                   ← for unit tests: fake users, a spy outbox, fake Kafka events
        └── TestKit.Integration/       ← for integration tests: containers, the app factory, JWTs, waiting helpers
```

**`/tests` ⇔ `/ShipmentService`:** the only link is one line in the test `.csproj`:

```xml
<ProjectReference Include="..\..\..\ShipmentService\ShipmentService.csproj" />
```

Because of it, `dotnet test` **builds ShipmentService first** and puts its DLL next to the test DLL, so the tests
can `new ShipmentService(...)` like any other class. The service never references the tests: production code
doesn't know the tests exist, and test code never ships.

**Mirror the folders.** `ShipmentService/Services/ShipmentService.cs` is tested in
`ShipmentService.UnitTests/Services/ShipmentService*Tests.cs`. When you test `ShipmentService/Core/Shipment.cs`,
put it in `ShipmentService.UnitTests/Core/ShipmentTests.cs`. That way you always know where a test lives.

## Running the tests

From the repo root:

```bash
# Everything in the solution
dotnet test LastMile.slnx

# Only the ShipmentService unit tests (fast, no Docker)
dotnet test tests/ShipmentService/ShipmentService.UnitTests

# Only the ShipmentService integration tests (needs Docker running)
dotnet test tests/ShipmentService/ShipmentService.IntegrationTests

# Only the ShipmentService contract tests (fast, no Docker)
dotnet test tests/Contracts/ShipmentService.ContractTests

# The other services follow the same pattern
dotnet test tests/ProfileService/ProfileService.UnitTests
dotnet test tests/FleetTrackingService/FleetTrackingService.IntegrationTests

# Every unit test, of all services (no Docker)
for p in tests/*/*.UnitTests; do dotnet test "$p"; done

# See each test's name and result instead of just the summary
dotnet test tests/ShipmentService/ShipmentService.UnitTests --logger "console;verbosity=detailed"

# Run a subset: by class, by method, or by name fragment
dotnet test tests/ShipmentService/ShipmentService.UnitTests --filter "FullyQualifiedName~ShipmentServiceCreateAsyncTests"
dotnet test tests/ShipmentService/ShipmentService.UnitTests --filter "FullyQualifiedName~CancelAsync"

# List the tests without running them
dotnet test tests/ShipmentService/ShipmentService.UnitTests --list-tests

# Code coverage (writes a coverage.cobertura.xml under TestResults/)
dotnet test tests/ShipmentService/ShipmentService.UnitTests --collect:"XPlat Code Coverage"
```

Unit tests need nothing running: no Docker, database, Kafka or other service. Integration tests need Docker,
which they use to start their own throwaway containers (Postgres, plus Kafka and Redis where the service uses them). `dotnet test LastMile.slnx` runs both kinds.

In VS Code (C# Dev Kit) or Rider, the tests also appear in the Test Explorer, where you can run or debug a single
one with a breakpoint.

## What a unit test here does (and doesn't)

A **unit test** checks one class's logic in isolation, in milliseconds. Everything outside the class is replaced
by a **test double**. For `ShipmentService`:

| Dependency               | Replaced by                                     | Why                                                   |
|--------------------------|-------------------------------------------------|-------------------------------------------------------|
| PostgreSQL (DbContext)   | EF Core InMemory database, a new one per test   | fast, isolated, no setup                              |
| ProfileService/AuthService | `FakeHttpHandler` under the real typed clients | the clients are `sealed`, so we fake the HTTP below them |
| Kafka outbox             | NSubstitute `IEventOutbox`                      | lets us assert which events were enqueued             |
| Logger                   | `NullLogger`                                    | not under test                                        |

**Not covered by unit tests, on purpose:** real SQL behaviour (check constraints, the "one active shipment per
driver" unique index, migrations), JWT validation, HTTP routing and status codes. Those are covered by
`ShipmentService.IntegrationTests/` (see its README.md). The InMemory provider silently ignores all of those SQL rules.

## Writing a new test: checklist

1. Pick the file that matches the use case (Create / Read / Transition), or create one that mirrors the source.
2. Name it `Method_Scenario_ExpectedResult`.
3. **Arrange** with the helpers in `ShipmentServiceTestBase` (`GivenClientProfile`, `GivenAccount`,
   `GivenShipmentInDb`) and `TestUsers`.
4. **Act**: call exactly one SUT method.
5. **Assert** the outcome. For failures, also assert that nothing was saved and no event was enqueued.
6. **Watch it fail once.** Break the rule it protects in the service (or flip the expected value), run it, see red,
   then undo. A test you've never seen fail may not be testing anything.

## Passed, failed, skipped

When a test finds a bug you can't fix right away, keep the test and mark it `Skip = "BUG: cause... Fix: ..."`: it describes the
correct behaviour and its reason shows in every run. Fix the service, delete the `Skip`, and the test guards the fix from then on.
That is how the 3 bugs listed in the service READMEs were handled (all fixed now, so nothing is skipped). Never skip a test
just because it fails and you don't know why.

## Where to start reading

ShipmentService (the basics, step by step) → ProfileService (access rules, Kafka) → FleetService (rules across two objects,
races) → FleetTrackingService (time, Redis, streams) → Contracts (agreements between services).
