# IdemFlow

[![CI](https://github.com/kzxl/idem-flow/actions/workflows/ci.yml/badge.svg)](https://github.com/kzxl/idem-flow/actions/workflows/ci.yml)
[![Release](https://github.com/kzxl/idem-flow/actions/workflows/release.yml/badge.svg)](https://github.com/kzxl/idem-flow/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-netstandard2.0%20%7C%20net8.0%20%7C%20net9.0-512BD4.svg)](#compatibility)

HTTP `Idempotency-Key` middleware, Minimal API endpoint filter, canonical SHA-256 request fingerprinting, and SQL Server 2012+ replay store for ASP.NET Core and .NET.

## Compatibility

| Package | Target frameworks | Dependencies | Notes |
| :--- | :--- | :--- | :--- |
| `IdemFlow.Abstractions` | `netstandard2.0` | None (0 deps) | Contracts, `IdempotencyRecord`, `IdempotencyOptions`, `ReservationResult`. |
| `IdemFlow.Core` | `netstandard2.0`; `net8.0`; `net9.0` | `IdemFlow.Abstractions` | `ScopedKeyBuilder`, `Sha256RequestFingerprintProvider`, `InMemoryIdempotencyStore`, `IdemDiagnostics`. |
| `IdemFlow.SqlServer` | `netstandard2.0`; `net8.0`; `net9.0` | `IdemFlow.Core`, `Dapper`, `Microsoft.Data.SqlClient` | SQL Server 2012+ atomic reserve, 2627/2601 race guard, chunked TTL purge. |
| `IdemFlow.AspNetCore` | `net8.0`; `net9.0` | `IdemFlow.Core`, `IdemFlow.SqlServer`, ASP.NET Core | `IdempotencyMiddleware`, `[Idempotent]`, `WithIdempotency()` filter, `IdemPruneBackgroundService`. |

## Quickstart

```csharp
builder.Services.AddIdemFlow(
    configureOptions: opt =>
    {
        opt.HeaderName = "Idempotency-Key";
        opt.RetentionDuration = TimeSpan.FromHours(24);
        opt.MaxRequestBodyBytes = 1024 * 1024;
        opt.MaxResponseBodyBytes = 2 * 1024 * 1024;
    },
    configureBuilder: flow => flow
        .UseSqlServer(connectionString)
        .EnableBackgroundPrune(TimeSpan.FromMinutes(15)));

var app = builder.Build();
app.UseRouting();
app.UseAuthentication();
app.UseIdemFlow();

// Minimal API opt-in
app.MapPost("/api/orders", CreateOrder).WithIdempotency();

// MVC controller opt-in
[HttpPost]
[Idempotent]
public async Task<IActionResult> CreateOrder(...) { ... }
```

## Semantics

| Scenario | HTTP response | Behavior |
| :--- | :--- | :--- |
| First request with key | Handler status | Stores `InProgress`, captures bounded response, marks `Completed`. |
| Retry with identical request | Original status + `Idempotency-Replayed: true` | Replays status, Content-Type, allowlisted headers, and body without re-running handler. |
| Same key, different payload | `422 Unprocessable Entity` | SHA-256 canonical fingerprint mismatch detected. |
| Concurrent in-flight request | `409 Conflict` + `Retry-After` | Prevents duplicate execution while first request runs. |
| Handler returns `5xx`, `408`, `429`, or throws | Original error | Releases reservation so client may retry safely. |
| Body exceeds `MaxRequestBodyBytes` | `413 Payload Too Large` | Bounded memory protection. |
| Streaming / SSE or oversized response | Handler response | Passed through without buffering/caching. |

## Architecture

See [docs/architecture.md](docs/architecture.md) for the request state machine, canonical fingerprinting format, and SQL Server 2012+ invariants.

## Building from source

```bash
dotnet restore IdemFlow.slnx
dotnet build IdemFlow.slnx -c Release --no-restore
dotnet test IdemFlow.slnx -c Release --no-build --verbosity minimal
dotnet pack IdemFlow.slnx -c Release --no-build -o artifacts/packages
```

## License

[MIT](LICENSE) © 2026 kzxl
