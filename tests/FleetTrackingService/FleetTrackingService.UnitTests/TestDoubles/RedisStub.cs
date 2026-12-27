using LastMile.Tracking.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using StackExchange.Redis;

namespace LastMile.Tracking.UnitTests.TestDoubles;

/// <summary>
/// A pretend Redis. Here a mocking library earns its keep: IDatabase has hundreds of methods, and we use two.
/// </summary>
/// <remarks>
/// Know what this does NOT test: the Lua scripts. They are text sent to Redis, and this stub never runs them. "An older ping
/// must not overwrite a newer one" lives in such a script, so only the integration tests, with a real Redis, can check it.
/// Mocking something and then believing it was tested is a very common mistake.
/// </remarks>
public sealed class RedisStub
{
    public IConnectionMultiplexer Connection { get; } = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _db = Substitute.For<IDatabase>();
    private readonly ITransaction _tx = Substitute.For<ITransaction>();

    /// <summary>The arguments of each accepted write, in order.</summary>
    public List<RedisValue[]> Writes { get; } = [];

    public RedisStub()
    {
        Connection.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(_db);
        _db.CreateTransaction(Arg.Any<object>()).Returns(_tx);
        WriteReturns(1);
    }

    /// <summary>What the write script answers: 1 = stored, 0 = ignored because a newer ping is already there.</summary>
    public void WriteReturns(int result) =>
        _db.ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(call =>
            {
                Writes.Add(call.Arg<RedisValue[]>());
                return RedisResult.Create((RedisValue)result);
            });

    public void IsDown() =>
        _tx.ExecuteAsync(Arg.Any<CommandFlags>())
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis is down"));

    public bool WasTakenOffTheMap(Guid driverId) =>
        _tx.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(ITransaction.KeyDeleteAsync) &&
                                     c.GetArguments()[0] is RedisKey key && key == LivePositionStore.DriverKey(driverId));
}
