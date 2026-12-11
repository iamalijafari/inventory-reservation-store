using Dapper;
using Npgsql;
using Ordering;
using Transport;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var data = NpgsqlDataSource.Create(builder.Configuration["DATABASE"]!);
builder.Services.AddSingleton(data);
builder.Services.AddSingleton<SubmitAttempt>();
builder.Services.AddSingleton<ReadAttempt>();
builder.Services.AddSingleton<ApplyOutcome>();
builder.Services.AddHttpClient("inventory", c => c.BaseAddress = new Uri(builder.Configuration["INVENTORY_URL"]!));
builder.Services.AddHostedService(sp => new Relay(data,builder.Configuration["BROKER"]!,Mail.Outcomes,Mail.Intents,
    body => sp.GetRequiredService<ApplyOutcome>().Handle(JsonSerializer.Deserialize<Outcome>(body)!),
    sp.GetRequiredService<ILogger<Relay>>()));
var app = builder.Build();
await using (var db = await data.OpenConnectionAsync())
    await db.ExecuteAsync(Mail.Schema + """
        CREATE TABLE IF NOT EXISTS attempt(id uuid PRIMARY KEY,product text NOT NULL,quantity int NOT NULL CHECK(quantity>0),
            status text NOT NULL,reservation uuid);
        """);
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/products/{id}", async (string id,IHttpClientFactory clients,CancellationToken ct) => {
    using var response = await clients.CreateClient("inventory").GetAsync("products/"+Uri.EscapeDataString(id),ct);
    return Results.Content(await response.Content.ReadAsStringAsync(ct),"application/json",statusCode:(int)response.StatusCode);
});
app.MapPost("/attempts",async (PlaceAttempt request,SubmitAttempt command) => {
    if (!request.IsValid) return Results.BadRequest();
    if (!await command.Handle(request)) return Results.Conflict();
    return Results.Accepted($"/attempts/{request.AttemptId}",new { request.AttemptId });
});
app.MapGet("/attempts/{id:guid}",async (Guid id,ReadAttempt query) =>
    await query.Handle(id) is { } view ? Results.Ok(view) : Results.NotFound());
await app.RunAsync();
