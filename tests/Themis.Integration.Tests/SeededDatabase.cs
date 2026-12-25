using Npgsql;

namespace Themis.Integration.Tests;

/// <summary>
/// A database of its own for one test class, bootstrapped, migrated and seeded exactly as the shared one, and dropped after the
/// class (RT-25, RR-149). The classes that assert what the fixture holds take it as their class fixture: xUnit orders the classes
/// of the collection by the checkout folder, so on the shared database their result depended on the class that ran before.
/// </summary>
public sealed class SeededDatabase : IAsyncLifetime
{
    private readonly PostgresFixture _server;

    public SeededDatabase(PostgresFixture server)
    {
        _server = server;
    }

    /// <summary>Superuser connection string to this class's own database.</summary>
    public string SuperuserConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync() => SuperuserConnectionString = await _server.CreateSeededDatabaseAsync(TestContext.Current.CancellationToken);

    /// <summary>Connection string for a login role against this class's own database.</summary>
    public string ConnectionStringFor(string role) =>
        new NpgsqlConnectionStringBuilder(SuperuserConnectionString) { Username = role, Password = PostgresFixture.TestRolePassword }.ConnectionString;

    public async ValueTask DisposeAsync()
    {
        if (SuperuserConnectionString.Length > 0)
        {
            await _server.DropDatabaseAsync(SuperuserConnectionString, CancellationToken.None);
        }
    }
}
