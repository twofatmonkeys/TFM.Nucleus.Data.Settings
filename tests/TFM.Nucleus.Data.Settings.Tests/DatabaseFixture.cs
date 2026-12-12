namespace TFM.Nucleus.Data.Settings.Tests;

/// <summary>
/// The xunit 2 shim over one <see cref="NucleusTestDatabase"/> from TFM.Nucleus.Testing: boots the
/// stack its collection shares and, through Xunit.SkippableFact, skips a test when the database is
/// not configured.
/// </summary>
public abstract class DatabaseFixture(NucleusTestDatabase database) : IAsyncLifetime
{
    private NucleusTestStack? _stack;

    public NucleusTestDatabase Database { get; } = database;

    public async Task InitializeAsync()
    {
        if (Database.IsConfigured)
            _stack = await Database.StartSharedStackAsync();
    }

    public virtual Task DisposeAsync()
    {
        _stack?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>The shared stack's manager, or skips the calling [SkippableFact] when the database is not configured.</summary>
    public IObjectDataManager RequireManager()
    {
        Skip.IfNot(Database.IsConfigured, Database.SkipReason);
        return _stack!.Manager;
    }
}

public sealed class SqlServerFixture() : DatabaseFixture(NucleusTestDatabase.SqlServer);

public sealed class PostgresFixture() : DatabaseFixture(NucleusTestDatabase.Postgres);

/// <summary>
/// SQLite needs nothing but a file, so it always runs: on the configured test database when there
/// is one, and otherwise on a file in the temp folder that is deleted afterwards.
/// </summary>
public sealed class SqliteFixture() : DatabaseFixture(Choose())
{
    private static string? _tempFile;

    private static NucleusTestDatabase Choose()
    {
        if (NucleusTestDatabase.Sqlite.IsConfigured)
            return NucleusTestDatabase.Sqlite;

        _tempFile = Path.Combine(Path.GetTempPath(), $"nucleus-settings-tests-{Guid.NewGuid():N}.db");
        return new SqliteTestDatabase(new NucleusTestDatabaseSettings("", _tempFile, "", ""));
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_tempFile is null)
            return;

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(_tempFile)!, Path.GetFileName(_tempFile) + "*"))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // A file the engine still holds is left for the temp folder's own clean-up.
            }
        }
    }
}

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SqlServer";
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "Postgres";
}

[CollectionDefinition(Name)]
public sealed class SqliteCollection : ICollectionFixture<SqliteFixture>
{
    public const string Name = "Sqlite";
}

// Every live-database suite, once per provider. A provider without settings skips.

[Collection(SqlServerCollection.Name)]
public sealed class SqlServerSettingsTests(SqlServerFixture fixture) : SettingsTests(fixture);

[Collection(PostgresCollection.Name)]
public sealed class PostgresSettingsTests(PostgresFixture fixture) : SettingsTests(fixture);

[Collection(SqliteCollection.Name)]
public sealed class SqliteSettingsTests(SqliteFixture fixture) : SettingsTests(fixture);
