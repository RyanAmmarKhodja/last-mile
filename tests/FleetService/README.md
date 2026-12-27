# FleetService tests

```bash
dotnet test tests/FleetService/FleetService.UnitTests          # about 1 s, needs nothing
dotnet test tests/FleetService/FleetService.IntegrationTests   # about 20 s, needs Docker (PostgreSQL + Kafka)
```

The rule everything turns around (decision D3): *available* means *ACTIVE, with an active vehicle, not carrying a parcel*.

| File | What it teaches |
|---|---|
| `UnitTests/Core/DriverTests`, `VehicleTests` | invariants: look for every way to break one |
| `UnitTests/Services/VehicleServiceTests` | one action that changes two objects: check both, and the events |
| `UnitTests/Services/UserEventHandlerTests` | business rejection (publish an event) vs technical fault (dead letter) |
| `UnitTests/Services/ShipmentEventHandlerTests` | events that arrive late, when the world has changed |
| `IntegrationTests/Api/FleetManagementTests` | one end-to-end story, and races settled by database indexes |
| `IntegrationTests/Events/ConsumedEventsTests` | two topics; why the inbox is needed even with careful handlers |
| `IntegrationTests/Database/DatabaseSchemaTests` | the same invariants, enforced a second time by PostgreSQL |

## Bugs these tests found (now fixed)

`Search_TreatsWildcardsAsNormalCharacters` and `List_AbsurdPageNumber_ReturnsAnEmptyPage_NotA500` found the same two bugs as in
ProfileService (the code had been copied): wildcard searches finding nothing, and a huge page number answering 500. Fixed in
`FleetQueries` (`LikeEscape`, `MaxPage`); the tests now guard against regressions.
