using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Npgsql;
using RabbitMQ.Client;
using Stockroom;
using Transport;

static void Check(bool passed,string description)
{
    if (!passed) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}
Check(!new Reserve("sample-001",0).IsValid && !new Reserve("",3).IsValid && new Reserve("sample-001",3).IsValid,
    "domain requires a named product and positive quantity");
var cs = Environment.GetEnvironmentVariable("DATABASE")!;
if (!new NpgsqlConnectionStringBuilder(cs).Database!.EndsWith("_test"))
    throw new Exception("Checks require a disposable inventory database ending in _test.");
await using var source = NpgsqlDataSource.Create(cs);
using var inventory = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("INVENTORY_URL")!) };
using var orders = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("ORDERS_URL")!) };
async Task<(int Stock,int Count)> State(string product)
{
    await using var db = await source.OpenConnectionAsync();
    return await db.QuerySingleAsync<(int,int)>("SELECT available,(SELECT count(*)::int FROM reservation WHERE product=@product) FROM product WHERE id=@product",new { product });
}
async Task Seed(string product)
{
    await using var db = await source.OpenConnectionAsync();
    await db.ExecuteAsync("INSERT INTO product VALUES (@product,3)",new { product });
}
var sample = "sample-001";
Check(await State(sample) == (3,0),"fresh seed has three units and zero reservations");
async Task<HttpResponseMessage> Post(string product) =>
    await inventory.PostAsJsonAsync("/reservations",new { productId=product,quantity=3 });
await using (var locker = await source.OpenConnectionAsync())
await using (var tx = await locker.BeginTransactionAsync())
{
    await locker.ExecuteAsync("SELECT id FROM product WHERE id=@sample FOR UPDATE",new { sample },tx);
    var requests = new[] { Post(sample), Post(sample) };
    await using var observer = await source.OpenConnectionAsync();
    var blocked = 0;
    for (var i=0; i<200 && blocked<2; i++)
    {
        blocked = await observer.ExecuteScalarAsync<int>("""
            SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database()
            AND state='active' AND wait_event_type='Lock' AND query LIKE 'UPDATE product SET available=%'
            """);
        if (blocked<2) await Task.Delay(25);
    }
    Check(blocked==2,"two independent HTTP transactions simultaneously blocked at the stock claim");
    await tx.CommitAsync();
    var responses = await Task.WhenAll(requests);
    var winner = responses.Single(r => (int)r.StatusCode==201);
    var loser = responses.Single(r => (int)r.StatusCode==409);
    var receipt = await winner.Content.ReadFromJsonAsync<JsonElement>();
    var id = receipt.GetProperty("reservationId").GetGuid();
    var problem = await loser.Content.ReadFromJsonAsync<JsonElement>();
    Check(receipt.GetProperty("productId").GetString()==sample && receipt.GetProperty("quantity").GetInt32()==3
        && loser.Content.Headers.ContentType?.MediaType=="application/problem+json"
        && problem.GetProperty("code").GetString()=="insufficient_stock","HTTP 201 receipt and HTTP 409 insufficient_stock problem");
    Check(await State(sample)==(0,1) && await observer.ExecuteScalarAsync<bool>(
        "SELECT EXISTS(SELECT 1 FROM reservation WHERE id=@id AND product=@sample AND quantity=3)",new { id,sample }),
        "fresh database read shows zero stock and exactly the matching reservation");
}
await using (var db = await source.OpenConnectionAsync())
{
    try {
        await db.ExecuteAsync("UPDATE product SET available=-1 WHERE id=@sample",new { sample });
        throw new Exception("Negative stock persisted.");
    } catch(PostgresException ex) when (ex.SqlState=="23514") { Check(true,"nonnegative constraint SQLSTATE 23514"); }
    await Seed("rollback");
    await db.ExecuteAsync("""
        CREATE FUNCTION fail_result() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION 'test failure before commit'; END; $$;
        CREATE TRIGGER test_failure BEFORE UPDATE ON result FOR EACH ROW EXECUTE FUNCTION fail_result();
        """);
    try { Check((int)(await Post("rollback")).StatusCode==500 && await State("rollback")==(3,0),
        "pre-commit failure rolls back stock deduction and reservation insert"); }
    finally { await db.ExecuteAsync("DROP TRIGGER test_failure ON result; DROP FUNCTION fail_result()"); }
}
await Seed("distributed");
async Task<JsonElement> Place(Guid attemptId)
{
    var response = await orders.PostAsJsonAsync("/attempts",new { attemptId,productId="distributed",quantity=3 });
    if ((int)response.StatusCode!=202) throw new Exception("Expected 202");
    for (var i=0;i<200;i++)
    {
        var result = await orders.GetFromJsonAsync<JsonElement>("/attempts/"+attemptId);
        if (result.GetProperty("status").GetString()!="pending") return result;
        await Task.Delay(100);
    }
    throw new Exception("Outcome timed out");
}
var outcomes = await Task.WhenAll(Place(Guid.NewGuid()),Place(Guid.NewGuid()));
var won = outcomes.Single(r => r.GetProperty("status").GetString()=="reserved");
Check(outcomes.Count(r => r.GetProperty("status").GetString()=="insufficient_stock")==1 && await State("distributed")== (0,1),
    "simultaneous Orders submissions through RabbitMQ yield one reserved and one insufficient_stock");
// Replenish enough to satisfy the replay, making a second deduction observable.
await using (var db = await source.OpenConnectionAsync())
    await db.ExecuteAsync("UPDATE product SET available=3 WHERE id='distributed'");
var winningId = won.GetProperty("attemptId").GetGuid();
using (var broker = new ConnectionFactory { Uri=new Uri(Environment.GetEnvironmentVariable("BROKER")!) }.CreateConnection())
using (var channel = broker.CreateModel())
{
    // A following sentinel on the same queue proves the replay has been consumed.
    var sentinel = Guid.NewGuid();
    await Seed("replay-marker");
    foreach(var intent in new[]{new Intent(winningId,"distributed",3),new Intent(sentinel,"replay-marker",1)})
        channel.BasicPublish("",Mail.Intents,null,JsonSerializer.SerializeToUtf8Bytes(intent));
    for(var i=0;i<200 && await State("replay-marker")!=(2,1);i++) await Task.Delay(100);
    Check(await State("replay-marker")== (2,1) && await State("distributed")== (3,1)
        && (await Place(winningId)).GetProperty("reservationId").GetGuid()==won.GetProperty("reservationId").GetGuid(),
        "duplicate intent consumed once logically and duplicate submission retains reservation ID");
}
