using Microsoft.Data.Sqlite;

namespace FleetBench.Data;

public sealed class BenchDbContext
{
    private readonly string _connectionString;
    private readonly string _schemaPath;

    public BenchDbContext(IConfiguration configuration)
    {
        var dbPath = configuration["FLEET_BENCH_DB_PATH"]
            ?? Path.Combine(AppContext.BaseDirectory, "fleet-bench.db");
        var fullPath = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 30,
        }.ToString();

        _schemaPath = Path.Combine(AppContext.BaseDirectory, "Data", "001_init.sql");
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
        return connection;
    }

    public void Initialize()
    {
        if (!File.Exists(_schemaPath))
        {
            throw new FileNotFoundException("SQLite schema file not found.", _schemaPath);
        }

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = File.ReadAllText(_schemaPath);
        command.ExecuteNonQuery();
    }
}
