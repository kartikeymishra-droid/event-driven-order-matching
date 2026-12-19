using Exchange.Domain;
using Microsoft.Data.SqlClient;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration["Role"] == "engine") builder.Services.AddHostedService<Pipeline>();
var app = builder.Build();
var connection = builder.Configuration.GetConnectionString("Exchange") ?? throw new InvalidOperationException("ConnectionStrings__Exchange is required");
async Task<SqlConnection> Open() { var c = new SqlConnection(connection); await c.OpenAsync(); return c; }
app.MapGet("/health", () => Results.Ok(new { status = "alive" }));
app.MapGet("/ready", async () => { await using var c = await Open(); return Results.Ok(); });
app.MapPost("/orders", async (OrderRequest request, HttpRequest http) => {
    var key = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > 128) return Results.BadRequest("Idempotency-Key (1–128 characters) required");
    var id = Guid.NewGuid();
    var order = new Order(id, request.Symbol, request.Side, request.Kind, request.Quantity, request.Price, 1);
    try { Book.Validate(order); } catch (ArgumentException e) { return Results.BadRequest(e.Message); }
    var payload = JsonSerializer.Serialize(request);
    await using var c = await Open();
    await using var tx = (SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
    using(var sequenceLock=new SqlCommand("DECLARE @r int; EXEC @r=sp_getapplock @Resource='exchange-pipeline',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; IF @r<0 THROW 51000,'Sequencing lock unavailable',1",c,tx)) await sequenceLock.ExecuteNonQueryAsync();
    using var existing = new SqlCommand("SELECT Id,Payload FROM Commands WITH(UPDLOCK,HOLDLOCK) WHERE ClientKey=@key",c,tx);
    existing.Parameters.AddWithValue("@key",key);
    using(var reader = await existing.ExecuteReaderAsync()) {
        if(await reader.ReadAsync()) { var oldId=reader.GetGuid(0); var same=reader.GetString(1)==payload; return same ? Results.Accepted($"/commands/{oldId}",new { commandId=oldId,orderId=oldId }) : Results.Conflict("Key reused with different payload"); }
    }
    using var insert = new SqlCommand("INSERT Commands(Id,ClientKey,Payload) VALUES(@id,@key,@payload)",c,tx);
    insert.Parameters.AddWithValue("@id",id); insert.Parameters.AddWithValue("@key",key); insert.Parameters.AddWithValue("@payload",payload);
    await insert.ExecuteNonQueryAsync(); await tx.CommitAsync();
    return Results.Accepted($"/commands/{id}",new { commandId=id,orderId=id });
});
app.MapGet("/commands/{id:guid}", async (Guid id) => {
    await using var c=await Open(); using var query=new SqlCommand("SELECT Payload FROM Commands WHERE Id=@id",c); query.Parameters.AddWithValue("@id",id);
    var payload=await query.ExecuteScalarAsync(); return payload is null ? Results.NotFound() : Results.Ok(new { commandId=id,status="Accepted",payload });
});
app.MapGet("/orders/{id:guid}", async (Guid id) => {
    await using var c=await Open(); using var q=new SqlCommand("SELECT Payload FROM EngineState WHERE Id=1",c);
    var payload=await q.ExecuteScalarAsync(); var state=payload is string s ? JsonSerializer.Deserialize<EngineState>(s) : null;
    var order=state?.Orders.SingleOrDefault(o=>o.Id==id); return order is null ? Results.NotFound() : Results.Ok(order);
});
app.MapGet("/executions", async () => {
    await using var c=await Open(); using var q=new SqlCommand("SELECT Payload FROM EngineState WHERE Id=1",c);
    var payload=await q.ExecuteScalarAsync(); return Results.Ok(payload is string s ? JsonSerializer.Deserialize<EngineState>(s)!.Executions : []);
});
app.MapPost("/orders/{id:guid}/cancel", async (Guid id,HttpRequest http) => {
    var key=http.Headers["Idempotency-Key"].ToString();
    if(string.IsNullOrWhiteSpace(key)||key.Length>128) return Results.BadRequest("Idempotency-Key required");
    var payload=JsonSerializer.Serialize(new { CancelId=id }); var commandId=Guid.NewGuid();
    await using var c=await Open(); await using var tx=(SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
    using(var sequenceLock=new SqlCommand("DECLARE @r int; EXEC @r=sp_getapplock @Resource='exchange-pipeline',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; IF @r<0 THROW 51000,'Sequencing lock unavailable',1",c,tx)) await sequenceLock.ExecuteNonQueryAsync();
    using var check=new SqlCommand("SELECT Id,Payload FROM Commands WITH(UPDLOCK,HOLDLOCK) WHERE ClientKey=@key",c,tx); check.Parameters.AddWithValue("@key",key);
    using(var reader=await check.ExecuteReaderAsync()) if(await reader.ReadAsync()) { var original=reader.GetGuid(0); return reader.GetString(1)==payload ? Results.Accepted($"/commands/{original}",new {commandId=original}) : Results.Conflict(); }
    using var insert=new SqlCommand("INSERT Commands(Id,ClientKey,Payload) VALUES(@id,@key,@payload)",c,tx);
    insert.Parameters.AddWithValue("@id",commandId); insert.Parameters.AddWithValue("@key",key); insert.Parameters.AddWithValue("@payload",payload);
    await insert.ExecuteNonQueryAsync(); await tx.CommitAsync(); return Results.Accepted($"/commands/{commandId}",new {commandId});
});
app.Run();
public sealed record OrderRequest(string Symbol, Side Side, Kind Kind, int Quantity, decimal? Price);



