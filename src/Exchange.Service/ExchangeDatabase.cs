using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Exchange.Service;

/// <summary>Whether a key was new or reused with the same payload, and the command it belongs to.</summary>
public sealed record Acceptance(Guid CommandId, bool Conflicts);

public sealed record CommandStatus(string Payload, bool Processed);

/// <summary>SQL Server access shared by the HTTP roles. The engine writes results in EngineStore.</summary>
public sealed class ExchangeDatabase(IConfiguration configuration)
{
    private readonly string connectionString = configuration.GetConnectionString("Exchange")
        ?? throw new InvalidOperationException("ConnectionStrings__Exchange is required");

    public async Task<SqlConnection> OpenAsync(CancellationToken token = default)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Stores the command once per client key. Its unpublished row is also its outbox entry, so
    /// acceptance and the intent to publish commit together.
    /// </summary>
    public async Task<Acceptance> AcceptAsync(string clientKey, string payload)
    {
        await using var connection = await OpenAsync();
        await using var transaction =
            (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);

        // Sharing the engine's lock means sequences become visible in the order they were assigned.
        using (var sequenceLock = new SqlCommand("""
            DECLARE @r int;
            EXEC @r = sp_getapplock @Resource='exchange-pipeline', @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=10000;
            IF @r < 0 THROW 51000, 'Sequencing lock unavailable', 1;
            """, connection, transaction))
            await sequenceLock.ExecuteNonQueryAsync();

        using (var existing = new SqlCommand(
            "SELECT Id, Payload FROM Commands WITH(UPDLOCK, HOLDLOCK) WHERE ClientKey=@key", connection, transaction))
        {
            existing.Parameters.AddWithValue("@key", clientKey);
            using var reader = await existing.ExecuteReaderAsync();
            if (await reader.ReadAsync())
                return new(reader.GetGuid(0), Conflicts: reader.GetString(1) != payload);
        }

        var id = Guid.NewGuid();
        using (var insert = new SqlCommand(
            "INSERT Commands(Id, ClientKey, Payload) VALUES(@id, @key, @payload)", connection, transaction))
        {
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@key", clientKey);
            insert.Parameters.AddWithValue("@payload", payload);
            await insert.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        return new(id, Conflicts: false);
    }

    public async Task<CommandStatus?> FindCommandAsync(Guid id, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var query = new SqlCommand("SELECT Payload, Processed FROM Commands WHERE Id=@id", connection);
        query.Parameters.AddWithValue("@id", id);
        using var reader = await query.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(reader.GetString(0), reader.GetBoolean(1)) : null;
    }

    /// <summary>The latest committed engine result, or null before the first command is processed.</summary>
    public async Task<MarketEvent?> ReadStateAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var query = new SqlCommand("SELECT Version, Payload FROM EngineState WHERE Id=1", connection);
        using var reader = await query.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(reader.GetInt64(0), JsonSerializer.Deserialize<EngineState>(reader.GetString(1))!)
            : null;
    }

    /// <summary>True when the schema exists and no poison command has halted processing.</summary>
    public async Task<bool> IsReadyAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        using var schema = new SqlCommand("""
            SELECT CASE WHEN OBJECT_ID('EngineState') IS NULL OR OBJECT_ID('MarketOutbox') IS NULL
                THEN 0 ELSE 1 END
            """, connection);
        if (Convert.ToInt32(await schema.ExecuteScalarAsync(token)) != 1) return false;
        using var halted = new SqlCommand("SELECT Halted FROM PipelineFailure WHERE Id=1", connection);
        return await halted.ExecuteScalarAsync(token) is not true;
    }
}
