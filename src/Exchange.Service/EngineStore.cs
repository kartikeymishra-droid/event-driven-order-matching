using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Exchange.Service;

/// <summary>The engine's SQL, on one open connection that also holds the pipeline lock.</summary>
public sealed class EngineStore(SqlConnection connection)
{
    private const int MaxAttempts = 5;

    /// <summary>One engine at a time, across all replicas. Returns false if another one is active.</summary>
    public async Task<bool> TryLockAsync(CancellationToken token)
    {
        using var command = new SqlCommand("""
            DECLARE @r int;
            EXEC @r = sp_getapplock @Resource='exchange-pipeline', @LockMode='Exclusive',
                @LockOwner='Session', @LockTimeout=1000;
            SELECT @r;
            """, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token)) >= 0;
    }

    public Task UnlockAsync(CancellationToken token) =>
        ExecuteAsync("EXEC sp_releaseapplock @Resource='exchange-pipeline', @LockOwner='Session'", token);

    public async Task<List<Guid>> UnpublishedCommandsAsync(CancellationToken token)
    {
        using var query = new SqlCommand("SELECT Id FROM Commands WHERE Published=0 ORDER BY Sequence", connection);
        using var reader = await query.ExecuteReaderAsync(token);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(token)) ids.Add(reader.GetGuid(0));
        return ids;
    }

    public Task MarkCommandPublishedAsync(Guid id, CancellationToken token) =>
        ExecuteAsync("UPDATE Commands SET Published=1 WHERE Id=@id", token, ("@id", id));

    public async Task<List<(long Version, string Payload)>> UnpublishedMarketEventsAsync(CancellationToken token)
    {
        using var query = new SqlCommand(
            "SELECT Version, Payload FROM MarketOutbox WHERE Published=0 ORDER BY Version", connection);
        using var reader = await query.ExecuteReaderAsync(token);
        var events = new List<(long, string)>();
        while (await reader.ReadAsync(token)) events.Add((reader.GetInt64(0), reader.GetString(1)));
        return events;
    }

    public Task MarkMarketEventPublishedAsync(long version, CancellationToken token) =>
        ExecuteAsync("UPDATE MarketOutbox SET Published=1 WHERE Version=@version", token, ("@version", version));

    public async Task<bool> HasUnprocessedCommandsAsync(CancellationToken token)
    {
        using var query = new SqlCommand("SELECT TOP(1) 1 FROM Commands WHERE Processed=0", connection);
        return await query.ExecuteScalarAsync(token) is not null;
    }

    public async Task<List<DurableCommand>> ReadCommandLogAsync(CancellationToken token)
    {
        using var query = new SqlCommand("SELECT Id, Sequence, Payload FROM Commands ORDER BY Sequence", connection);
        using var reader = await query.ExecuteReaderAsync(token);
        var commands = new List<DurableCommand>();
        while (await reader.ReadAsync(token))
            commands.Add(new(reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2)));
        return commands;
    }

    /// <summary>State, processed flags, market event and executions commit together or not at all.</summary>
    public async Task SaveAsync(long version, EngineState state, CancellationToken token)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        using (var save = new SqlCommand("""
            UPDATE EngineState SET Payload=@payload, Version=@version WHERE Id=1;
            IF @@ROWCOUNT=0 INSERT EngineState(Id, Payload, Version) VALUES(1, @payload, @version);
            UPDATE Commands SET Processed=1 WHERE Sequence<=@version AND Processed=0;
            IF NOT EXISTS(SELECT 1 FROM MarketOutbox WHERE Version=@version)
                INSERT MarketOutbox(Version, Payload) VALUES(@version, @event);
            """, connection, transaction))
        {
            save.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(state));
            save.Parameters.AddWithValue("@version", version);
            save.Parameters.AddWithValue("@event", JsonSerializer.Serialize(new MarketEvent(version, state)));
            await save.ExecuteNonQueryAsync(token);
        }

        // Replay yields every fill since the beginning. Only the new ones need a row.
        var stored = await StoredExecutionsAsync(transaction, token);
        foreach (var execution in state.Executions)
            if (!stored.Contains((execution.CommandId, execution.Index)))
                await InsertExecutionAsync(execution, transaction, token);
        await transaction.CommitAsync(token);
    }

    private async Task<HashSet<(Guid, int)>> StoredExecutionsAsync(SqlTransaction transaction, CancellationToken token)
    {
        using var query = new SqlCommand("SELECT CommandId, FillIndex FROM Executions", connection, transaction);
        using var reader = await query.ExecuteReaderAsync(token);
        var keys = new HashSet<(Guid, int)>();
        while (await reader.ReadAsync(token)) keys.Add((reader.GetGuid(0), reader.GetInt32(1)));
        return keys;
    }

    private async Task InsertExecutionAsync(Execution execution, SqlTransaction transaction, CancellationToken token)
    {
        using var insert = new SqlCommand("""
            INSERT Executions(CommandId, FillIndex, Maker, Taker, Quantity, Price)
            VALUES(@id, @index, @maker, @taker, @quantity, @price)
            """, connection, transaction);
        insert.Parameters.AddWithValue("@id", execution.CommandId);
        insert.Parameters.AddWithValue("@index", execution.Index);
        insert.Parameters.AddWithValue("@maker", execution.Fill.Maker);
        insert.Parameters.AddWithValue("@taker", execution.Fill.Taker);
        insert.Parameters.AddWithValue("@quantity", execution.Fill.Quantity);
        insert.Parameters.Add(new("@price", SqlDbType.Decimal)
        {
            Precision = 38,
            Scale = 2,
            Value = execution.Fill.Price
        });
        await insert.ExecuteNonQueryAsync(token);
    }

    public async Task<bool> IsHaltedAsync(CancellationToken token)
    {
        using var query = new SqlCommand("SELECT Halted FROM PipelineFailure WHERE Id=1", connection);
        return await query.ExecuteScalarAsync(token) is true;
    }

    /// <summary>Counts the failure durably, so a restart does not reset the limit.</summary>
    public async Task<(int Attempts, bool Halted)> RecordFailureAsync(CancellationToken token)
    {
        using var command = new SqlCommand("""
            UPDATE PipelineFailure
            SET Attempts=Attempts+1, Halted=CASE WHEN Attempts+1>=@max THEN 1 ELSE 0 END,
                LastFailureAt=SYSUTCDATETIME()
            WHERE Id=1;
            IF @@ROWCOUNT=0 INSERT PipelineFailure VALUES(1, 1, 0, SYSUTCDATETIME());
            SELECT Attempts FROM PipelineFailure WHERE Id=1;
            """, connection);
        command.Parameters.AddWithValue("@max", MaxAttempts);
        var attempts = Convert.ToInt32(await command.ExecuteScalarAsync(token));
        return (attempts, attempts >= MaxAttempts);
    }

    public Task ClearFailuresAsync(CancellationToken token) =>
        ExecuteAsync("DELETE PipelineFailure WHERE Id=1", token);

    private async Task ExecuteAsync(string sql, CancellationToken token, params (string Name, object Value)[] parameters)
    {
        using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(token);
    }
}
