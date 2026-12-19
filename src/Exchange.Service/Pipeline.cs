using Exchange.Domain;
using Microsoft.Data.SqlClient;
using RabbitMQ.Client;
using System.Text;
using System.Text.Json;

public sealed record DurableCommand(Guid Id, long Sequence, string Payload);
public sealed record Execution(Guid CommandId, int Index, Fill Fill);
public sealed record EngineState(Order[] Orders, Execution[] Executions);
public sealed class Pipeline(IConfiguration configuration, ILogger<Pipeline> log) : BackgroundService
{
    private string Connection => configuration.GetConnectionString("Exchange")!;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Run(stoppingToken); }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested) { log.LogError(e,"Pipeline disconnected; replay required before next processing attempt"); await Task.Delay(2000,stoppingToken); }
        }
    }
    private async Task Run(CancellationToken token)
    {
        var factory = new ConnectionFactory { HostName=configuration["RabbitHost"]??"rabbit", UserName="exchange", Password=configuration["RabbitPassword"]! };
        await using var connection=await factory.CreateConnectionAsync(token);
        await using var channel=await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled:true,publisherConfirmationTrackingEnabled:true),token);
        await channel.QueueDeclareAsync("commands",true,false,false,cancellationToken:token);
        while (!token.IsCancellationRequested)
        {
            await using var sql=new SqlConnection(Connection); await sql.OpenAsync(token);
            // One database session lock fences all replicas and serializes publication/processing.
            using var gate=new SqlCommand("DECLARE @r int; EXEC @r=sp_getapplock @Resource='exchange-pipeline',@LockMode='Exclusive',@LockOwner='Session',@LockTimeout=1000; SELECT @r",sql);
            if(Convert.ToInt32(await gate.ExecuteScalarAsync(token))<0) continue;
            try
            {
                var pending=new List<Guid>();
                using(var query=new SqlCommand("SELECT Id FROM Commands WHERE Published=0 ORDER BY Sequence",sql))
                using(var reader=await query.ExecuteReaderAsync(token)) while(await reader.ReadAsync(token)) pending.Add(reader.GetGuid(0));
                foreach(var id in pending)
                {
                    await channel.BasicPublishAsync("","commands",true,new BasicProperties { Persistent=true,MessageId=id.ToString() },Encoding.UTF8.GetBytes(id.ToString()),token);
                    using var mark=new SqlCommand("UPDATE Commands SET Published=1 WHERE Id=@id",sql); mark.Parameters.AddWithValue("@id",id); await mark.ExecuteNonQueryAsync(token);
                }
                var delivery=await channel.BasicGetAsync("commands",false,token);
                if(delivery is not null)
                {
                    // Messages are durable wakeups. SQL sequence, rather than arrival order, is authoritative.
                    await Process(sql,token);
                    await channel.BasicAckAsync(delivery.DeliveryTag,false,token);
                }
            }
            finally { using var release=new SqlCommand("EXEC sp_releaseapplock @Resource='exchange-pipeline',@LockOwner='Session'",sql); await release.ExecuteNonQueryAsync(token); }
            await Task.Delay(100,token);
        }
    }
    private static async Task Process(SqlConnection sql,CancellationToken token)
    {
        var commands=new List<DurableCommand>();
        using(var query=new SqlCommand("SELECT Id,Sequence,Payload FROM Commands ORDER BY Sequence",sql))
        using(var reader=await query.ExecuteReaderAsync(token)) while(await reader.ReadAsync(token)) commands.Add(new(reader.GetGuid(0),reader.GetInt64(1),reader.GetString(2)));
        var books=new Dictionary<string,Book> { ["ALFA"]=new("ALFA"),["BETA"]=new("BETA") };
        var fills=new List<Execution>();
        // Fresh replay on every attempt means a failed commit can never leave divergent in-memory state.
        foreach(var command in commands)
        {
            using var document=JsonDocument.Parse(command.Payload);
            var root=document.RootElement;
            if(root.TryGetProperty("CancelId",out var cancel))
            {
                var id=cancel.GetGuid(); foreach(var book in books.Values) book.Cancel(id);
            }
            else
            {
                var request=JsonSerializer.Deserialize<OrderRequest>(command.Payload)!;
                var order=new Order(command.Id,request.Symbol,request.Side,request.Kind,request.Quantity,request.Price,command.Sequence);
                var executions=books[request.Symbol].Submit(order);
                fills.AddRange(executions.Select((fill,index)=>new Execution(command.Id,index,fill)));
            }
        }
        var state=new EngineState(books.Values.SelectMany(b=>b.Orders).ToArray(),fills.ToArray());
        await using var tx=(SqlTransaction)await sql.BeginTransactionAsync(token);
        using var save=new SqlCommand("UPDATE EngineState SET Payload=@payload,Version=@version WHERE Id=1; IF @@ROWCOUNT=0 INSERT EngineState(Id,Payload,Version) VALUES(1,@payload,@version); UPDATE Commands SET Processed=1 WHERE Sequence<=@version",sql,tx);
        save.Parameters.AddWithValue("@payload",JsonSerializer.Serialize(state)); save.Parameters.AddWithValue("@version",commands.LastOrDefault()?.Sequence??0);
        await save.ExecuteNonQueryAsync(token); await tx.CommitAsync(token);
    }
}
