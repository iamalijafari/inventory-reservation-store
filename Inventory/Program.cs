using System.Text.Json;
using Dapper;
using Npgsql;
using Stockroom;
using Transport;

var builder = WebApplication.CreateBuilder(args);
var data = NpgsqlDataSource.Create(builder.Configuration["DATABASE"]!);
builder.Services.AddSingleton(data);
builder.Services.AddSingleton<ClaimStock>();
builder.Services.AddSingleton<ReadProduct>();
builder.Services.AddHostedService(sp => new Relay(data, builder.Configuration["BROKER"]!, Mail.Intents, Mail.Outcomes,
    async body => {
        var intent = JsonSerializer.Deserialize<Intent>(body)!;
        await sp.GetRequiredService<ClaimStock>().Handle(intent.AttemptId, new(intent.ProductId, intent.Quantity), true);
    }, sp.GetRequiredService<ILogger<Relay>>()));
var app = builder.Build();
await using (var db = await data.OpenConnectionAsync())
    await db.ExecuteAsync(Mail.Schema + """
        CREATE TABLE IF NOT EXISTS product(id text PRIMARY KEY, available int NOT NULL CHECK(available>=0));
        CREATE TABLE IF NOT EXISTS reservation(id uuid PRIMARY KEY, product text NOT NULL REFERENCES product(id),
            quantity int NOT NULL CHECK(quantity>0));
        CREATE TABLE IF NOT EXISTS result(attempt uuid PRIMARY KEY,status text NOT NULL,reservation uuid REFERENCES reservation(id));
        INSERT INTO product VALUES ('sample-001',3) ON CONFLICT DO NOTHING;
        """);
app.MapGet("/products/{id}", async (string id, ReadProduct query) =>
    await query.Handle(id) is { } product ? Results.Ok(product) : Results.NotFound());
app.MapPost("/reservations", async (Reserve request, ClaimStock command) => {
    if (!request.IsValid) return Results.ValidationProblem(new Dictionary<string,string[]> { ["reservation"]=["Choose a product and positive quantity."] });
    var outcome = await command.Handle(Guid.NewGuid(), request, false);
    return outcome.ReservationId.HasValue
        ? Results.Json(new { outcome.ReservationId, request.ProductId, request.Quantity }, statusCode:201)
        : Results.Problem(statusCode:409,title:"Insufficient stock",extensions:new Dictionary<string,object?> { ["code"]="insufficient_stock" });
});
await app.RunAsync();
