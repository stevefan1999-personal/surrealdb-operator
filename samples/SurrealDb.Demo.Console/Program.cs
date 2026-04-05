using Microsoft.Extensions.DependencyInjection;
using SurrealDb.Net;
using SurrealDb.Net.Models;

var endpoint = args.Length > 0 ? args[0] : "http://localhost:8000";
var username = args.Length > 1 ? args[1] : "root";
var password = args.Length > 2 ? args[2] : "root";

Console.WriteLine($"Connecting to SurrealDB at {endpoint} as {username}...");

var options = SurrealDbOptions
  .Create()
  .WithEndpoint(endpoint)
  .WithNamespace("demo")
  .WithDatabase("demo")
  .WithUsername(username)
  .WithPassword(password)
  .Build();

await using var db = new SurrealDbClient(options);
await db.Connect();

// SurrealDB v3 requires explicit namespace/database creation
await db.RawQuery("DEFINE NAMESPACE IF NOT EXISTS demo; DEFINE DATABASE IF NOT EXISTS demo;", null);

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
foreach (var person in persons)
  Console.WriteLine($"  {person.Id} — {person.Name}, age {person.Age}");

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
foreach (var person in remaining)
  Console.WriteLine($"  {person.Id} — {person.Name}, age {person.Age}");

Console.WriteLine("\nDemo complete.");

// Cleanup
await db.Delete("person");

class Person : Record
{
  public string Name { get; set; } = string.Empty;
  public int    Age  { get; set; }
}
