# FleetTrackingService tests

```bash
dotnet test tests/FleetTrackingService/FleetTrackingService.UnitTests          # about 1 s, needs nothing
dotnet test tests/FleetTrackingService/FleetTrackingService.IntegrationTests   # about 25 s, needs Docker (PostGIS + Redis + Kafka)
```

The most advanced of the three: time, Redis scripts, live streams and timer jobs. Read ProfileService's tests first.

| File | What it teaches |
|---|---|
| `UnitTests/TestDoubles/TrackingTestBase` | controlling time with `FakeTimeProvider` |
| `UnitTests/TestDoubles/RedisStub` | when a mocking library pays off, and what a mock does **not** test |
| `UnitTests/Core/TrackingRulesTests` | limits, `NaN`, a truth table for "on shift" |
| `UnitTests/Services/EventHandlerTests` | events out of order, replays, cache invalidation |
| `IntegrationTests/Api/TelemetryAndLiveMapTests` | Lua scripts in a real Redis; simulating an outage with a second app |
| `IntegrationTests/Api/PublicTrackingTests` | privacy checked on the raw JSON; testing a stream that never ends |
| `IntegrationTests/Background/BackgroundJobsTests` | timer jobs, time travel, and the story of a flaky test and its cure |
| `IntegrationTests/Database/DatabaseSchemaTests` | partitions and PostGIS, which EF knows nothing about |

## Bug these tests found (now fixed)

`Delivered_TheDriversOwnNextPingIsNoLongerTagged` (unit): for up to 5 seconds after a delivery, the driver's own pings still carried
the finished shipment, so a customer with the public stream open could keep seeing the driver. The event handler cleared only one of
the two cache keys for that driver; it now clears both.
