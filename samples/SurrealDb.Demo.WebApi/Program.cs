using SurrealDb.Net;
using SurrealDb.Net.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSurreal(builder.Configuration.GetConnectionString("SurrealDB")!);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI();

var todos = app.MapGroup("/api/todos");

todos.MapGet("/", async (ISurrealDbClient db, CancellationToken ct) =>
{
    var results = await db.Select<Todo>("todo", ct);
    return Results.Ok(results);
});

todos.MapPost("/", async (TodoRequest req, ISurrealDbClient db, CancellationToken ct) =>
{
    var todo = new Todo
    {
        Title     = req.Title,
        Completed = false,
        CreatedAt = DateTime.UtcNow,
    };
    var created = await db.Create("todo", todo, ct);
    return Results.Created($"/api/todos/{created.Id}", created);
});

todos.MapPut("/{id}", async (string id, TodoRequest req, ISurrealDbClient db, CancellationToken ct) =>
{
    var existing = await db.Select<Todo>(("todo", id), ct);
    if (existing is null) return Results.NotFound();

    existing.Title     = req.Title;
    existing.Completed = req.Completed ?? existing.Completed;
    var result = await db.Upsert(existing, ct);
    return Results.Ok(result);
});

todos.MapDelete("/{id}", async (string id, ISurrealDbClient db, CancellationToken ct) =>
{
    var deleted = await db.Delete(("todo", id), ct);
    return deleted ? Results.NoContent() : Results.NotFound();
});

app.Run();

// Record must implement IRecord — extend Record which provides Id { get; set; }
class Todo : Record
{
    public string   Title     { get; set; } = string.Empty;
    public bool     Completed { get; set; }
    public DateTime CreatedAt { get; set; }
}

record TodoRequest(string Title, bool? Completed);
