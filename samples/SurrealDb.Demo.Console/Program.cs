using SurrealDb.Net;
using SurrealDb.Net.Models;
using SurrealDb.Net.Models.Auth;

var endpoint = args.Length > 0 ? args[0] : "http://localhost:8000";

Console.WriteLine($"Connecting to SurrealDB at {endpoint}...");

await using var db = new SurrealDbClient(endpoint);

await db.SignIn(new RootAuth { Username = "root", Password = "root" });
await db.Use("demo", "demo");

Console.WriteLine("Connected. Running CRUD demo...\n");

// Create
Console.WriteLine("=== CREATE ===");
var alice = await db.Create("person", new Person { Name = "Alice", Age = 30 });
var bob   = await db.Create("person", new Person { Name = "Bob",   Age = 25 });
Console.WriteLine($"Created: {alice.Id} — {alice.Name}, age {alice.Age}");
Console.WriteLine($"Created: {bob.Id}   — {bob.Name}, age {bob.Age}");

// Query all
Console.WriteLine("\n=== SELECT ALL ===");
var persons = await db.Select<Person>("person");
foreach (var p in persons)
    Console.WriteLine($"  {p.Id} — {p.Name}, age {p.Age}");

// Update
Console.WriteLine("\n=== UPDATE ===");
alice.Age = 31;
var updated = await db.Upsert(alice);
Console.WriteLine($"Updated: {updated.Id} — {updated.Name}, age {updated.Age}");

// Delete
Console.WriteLine("\n=== DELETE ===");
await db.Delete(bob.Id!);
Console.WriteLine($"Deleted: {bob.Id}");

// Confirm deletion
Console.WriteLine("\n=== SELECT AFTER DELETE ===");
var remaining = await db.Select<Person>("person");
foreach (var p in remaining)
    Console.WriteLine($"  {p.Id} — {p.Name}, age {p.Age}");

Console.WriteLine("\nDemo complete.");

// Cleanup
await db.Delete("person");

// Record must implement IRecord — extend Record which provides Id { get; set; }
class Person : Record
{
    public string Name { get; set; } = string.Empty;
    public int    Age  { get; set; }
}
