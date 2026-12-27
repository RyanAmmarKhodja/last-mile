# ShipmentService contract tests

## The problem contract tests solve

ShipmentService talks to other services, and each one is built, tested and deployed **on its own**:

```
                 shipment.lifecycle.v1 (Kafka)
  ShipmentService ─────────────────────────────► FleetService        ShipmentService = PROVIDER
        │
        │ HTTP (M2M)
        ├──────────────► AuthService     GET users/lookup, POST auth/m2m/token
        ├──────────────► ProfileService  GET profiles/clients/{id}, /by-user/{userId}      ShipmentService = CONSUMER
        └──────────────► FleetService    GET fleet/drivers/{id}, fleet/drivers?available=…
```

Suppose someone renames `driverId` in `ShipmentDispatched`. ShipmentService's unit tests pass, because the service
agrees with itself. Its integration tests pass too, since they start only ShipmentService. FleetService's tests pass
because they still use the old shape. It gets deployed, and in production FleetService stops freeing drivers.

A **contract test** writes the agreement between two services down and fails as soon as either side drifts from it.
It's a test that looks at **both sides of a boundary**.

| Test type   | Question it answers                                        | Speed   | Here          |
|-------------|------------------------------------------------------------|---------|---------------|
| Unit        | Is this class's logic right?                               | ms      | 45 tests      |
| Integration | Does this service work with its real DB / HTTP pipeline?   | seconds | 29 tests      |
| **Contract**| **Can this service still talk to the services around it?** | **ms**  | **39 tests**  |

## Running them

No Docker, no database, nothing to start:

```bash
dotnet test tests/Contracts/ShipmentService.ContractTests

# after an intended, SAFE change to an event: approve the new contract, then commit Approved/
APPROVE_CONTRACTS=1 dotnet test tests/Contracts/ShipmentService.ContractTests
```

## What's in here

```
ShipmentService.ContractTests/
├── Approved/shipment.lifecycle.v1/*.schema.json   THE CONTRACT: approved JSON Schema of each published event
├── Infrastructure/
│   ├── ApprovedContracts.cs       reads/writes Approved/, the APPROVE_CONTRACTS=1 workflow
│   ├── SchemaCompatibility.cs     classifies each schema change as ADDITIVE or BREAKING
│   └── CapturingOutbox.cs         records the exact JSON the publisher would put in the outbox
├── Events/                        ShipmentService as PROVIDER
│   ├── EventSchemaContractTests.cs         current C# records vs approved schemas
│   ├── PublishedEventsConformTests.cs      real publisher output validated against approved schemas
│   ├── FleetServiceConsumerContractTests.cs  what FleetService reads, via FleetService's own read path
│   └── SchemaEvolutionRulesTests.cs        tests of the compatibility checker itself
└── Http/                          ShipmentService as CONSUMER
    └── DownstreamApiContractTests.cs  provider DTOs → ShipmentService read models; routes; enum values
```

The project references AuthService, ProfileService and FleetService. That's what makes it a contract test: it sees
both sides of every boundary.

## The four ideas, one file each

**1. Snapshot the agreement (`EventSchemaContractTests`).**
The JSON Schema of each event is generated from the C# records by the same code that registers it with the Schema
Registry in production. It's compared with the **approved** copy in `Approved/`. The approved files only change when
a person approves a change, so they show up as a diff in the PR, which is where a reviewer should ask
*"who consumes this?"*.

**2. Not every change is equal (`SchemaCompatibility` + `SchemaEvolutionRulesTests`).**
The rules come from `documents/kafka-architecture.md` §4 (FORWARD_TRANSITIVE: consumers that haven't upgraded must
still be able to read the new data):

| Change                                    | Verdict     | What to do                                  |
|-------------------------------------------|-------------|---------------------------------------------|
| add an optional field (`string? X = null`)| additive    | approve with `APPROVE_CONTRACTS=1`, commit   |
| add a required field (no default)         | **breaking**| give it a default value                     |
| remove / rename a field                   | **breaking**| new topic version `shipment.lifecycle.v2`   |
| change a type, make a field nullable      | **breaking**| new topic version                           |
| add an enum value                         | **breaking**| new topic version, or use a string          |

Breaking changes can't be approved: the test keeps failing until the change is reverted.

**3. Check real output, not only shapes (`PublishedEventsConformTests`).**
A correct record can still be filled wrongly. This drives the real `Shipment` + `ShipmentEventPublisher` through
every transition, including edge cases like "cancelled before dispatch, driverId = null". Each message is then
validated against the approved schema with a JSON Schema validator. In Pact terms this is **provider verification**.

**4. Let the consumer say what it needs (`FleetServiceConsumerContractTests`).**
This is the idea behind **consumer-driven contracts** (and Pact). FleetService only reads `driverId`, so its
expectations list exactly that. When it fails, the message names the consumer that would break:
`FleetService reads ShipmentDispatched.driverId, but the contract no longer has it.`

On the HTTP side (`DownstreamApiContractTests`) the roles flip. The provider's **real** DTO (e.g. ProfileService's
`ClientProfileDto`) is serialized and read back into ShipmentService's own read model (`ClientProfile`). The tests
also check, by reflection over the provider's controllers, that every URL ShipmentService calls still exists, and
that the enum names ShipmentService compares as strings (`"ACTIVE"`, `"CLIENT"`) are still there.

## Proof that they catch real breaks

Each of these changes was made on purpose, the tests were run, and the change was reverted:

| Change made                                                                 | What failed |
|-----------------------------------------------------------------------------|-------------|
| `[JsonPropertyName("courierId")]` on `ShipmentDispatched.DriverId` (compiles!) | schema test: `[Breaking] $.data.driverId: field removed or renamed`; Fleet test: *FleetService reads ShipmentDispatched.driverId…*; conformance test |
| `string? Note = null` added to `ShipmentCreated`                            | schema test: `[Additive] $.data.note: new optional field`, which needs approval |
| ProfileService route `by-user/{userId}` → `by-owner/{userId}`               | route test: *ShipmentService calls GET …/by-user/{} but ProfileService doesn't serve it anymore* |

The first row is the scary one. The compiler can't help, and every other test suite in the repo stays green.

## Lessons learned while building this

- **A round trip in one build can't represent the old consumer.** Serializing and deserializing with the same C#
  record passes even after a wire-level rename, because both sides "upgrade" together in the same build. In
  production the already-deployed FleetService still has the old record. The approved schema is what represents it.
- **Check the code about to ship, not only the approved file.** The FleetService expectations first read the
  *approved* schema and stayed green during the rename. They now read the *current* schema, so they fail and name
  the consumer.
- **Test your test tooling.** If the compatibility checker called everything "additive", every contract test
  would pass while protecting nothing. `SchemaEvolutionRulesTests` guards against that.

## Limits, and where you'd go next

- **Provider JSON settings are copied, not read.** `DownstreamApiContractTests` assumes the providers serialize with
  Web defaults and string enums, as their `Program.cs` says today. If a provider changed those settings, this
  project wouldn't notice. Verifying against a *running* provider would.
- **Only one consumer is modelled.** Add a `<Consumer>ConsumerContractTests` file for each new consumer of
  `shipment.lifecycle.v1` (e.g. FleetTrackingService, a future NotificationService).
- **The portal isn't covered.** ShipmentService's own HTTP API is consumed by `mile-portal` (TypeScript). A next
  step would be to snapshot the OpenAPI document (`/openapi/v1.json`) the same way as the event schemas.
- **Pact.** In a polyrepo, or with teams that release independently, you'd use
  [Pact](https://docs.pact.io/) (PactNet for .NET). Consumers publish their expectations to a Pact Broker, and
  providers verify them in CI. The ideas are the same as here; the broker handles sharing the contracts across
  repositories and versions.
