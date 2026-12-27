# ProfileService tests

```bash
dotnet test tests/ProfileService/ProfileService.UnitTests          # about 1 s, needs nothing
dotnet test tests/ProfileService/ProfileService.IntegrationTests   # about 20 s, needs Docker (PostgreSQL + Kafka)
```

**Start here** if you read the three new services: it is the simplest one, and its comments explain ideas the others reuse.

| File | What it teaches |
|---|---|
| `UnitTests/Core/ProfileRulesTests` | pure functions, boundary testing (limit and limit + 1) |
| `UnitTests/Core/ClientProfileTests` | a state machine tested as a table |
| `UnitTests/Services/ClientProfileServiceTests` | access rules: the refusals are the tests that matter |
| `UnitTests/Services/UserEventHandlerTests` | event handlers: idempotence, and what to ignore |
| `IntegrationTests/Api/AuthorizationTests` | the spec's permission table as a `[Theory]`; 401 vs 403 |
| `IntegrationTests/Api/ClientProfilesTests` | what only the full app shows; a race that only a unique index can settle |
| `IntegrationTests/Events/UserEventsTests` | a real Kafka broker, duplicates, the dead-letter topic, waiting without `Task.Delay` |

## Bugs these tests found (now fixed)

| Test | Bug it found | Fix |
|---|---|---|
| `List_Search_TreatsWildcardsAsNormalCharacters` | searching for text with `%` or `_` found nothing: EF generated `ILIKE ... ESCAPE ''`, which disabled the escaping | `ILike(column, pattern, ProfileQueries.LikeEscape)` |
| `List_AbsurdPageNumber_ReturnsAnEmptyPage_NotA500` | `?page=30000000&pageSize=100` answered 500: `(page - 1) * pageSize` overflowed `int` | page capped at `ProfileQueries.MaxPage` |

Both tests were first written with a `Skip` describing the bug. Once the service was fixed, the `Skip` was removed and they became
regression tests: if someone reintroduces either bug, they fail.
