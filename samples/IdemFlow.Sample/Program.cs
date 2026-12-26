using System.Text;
using IdemFlow.Abstractions;
using IdemFlow.Core;

var store = new InMemoryIdempotencyStore();
var fingerprinter = new Sha256RequestFingerprintProvider();
var options = new IdempotencyOptions();

var key = ScopedKeyBuilder.Build("tenant-a", "POST", "/api/orders", "req-001");
var hash = fingerprinter.ComputeFingerprint(new IdempotentRequestDescriptor
{
    Method = "POST",
    Path = "/api/orders",
    ContentType = "application/json",
    Body = Encoding.UTF8.GetBytes("{\"amount\":100}")
});

var first = await store.TryReserveAsync(key, "tenant-a", hash, options.InProgressLockDuration, options.RetentionDuration);
Console.WriteLine($"First attempt: {first.Outcome}");

await store.CompleteAsync(new IdempotencyRecord
{
    StorageKey = key,
    Scope = "tenant-a",
    RequestHash = hash,
    StatusCode = 201,
    ContentType = "application/json",
    ResponseBody = Encoding.UTF8.GetBytes("{\"id\":42}"),
    CreatedUtc = DateTime.UtcNow,
    ExpiresUtc = DateTime.UtcNow.Add(options.RetentionDuration)
});

var replay = await store.TryReserveAsync(key, "tenant-a", hash, options.InProgressLockDuration, options.RetentionDuration);
Console.WriteLine($"Second attempt: {replay.Outcome} (HTTP {replay.Existing?.StatusCode})");

var differentHash = fingerprinter.ComputeFingerprint(new IdempotentRequestDescriptor
{
    Method = "POST",
    Path = "/api/orders",
    ContentType = "application/json",
    Body = Encoding.UTF8.GetBytes("{\"amount\":999}")
});
var mismatch = await store.TryReserveAsync(key, "tenant-a", differentHash, options.InProgressLockDuration, options.RetentionDuration);
Console.WriteLine($"Tampered payload: {mismatch.Outcome}");
