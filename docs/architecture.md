# IdemFlow Architecture

IdemFlow guards mutating HTTP endpoints against duplicate submission using scoped SHA-256 keys, canonical request fingerprinting, bounded response capture, and SQL Server 2012+ atomic reservations.

## 1. Request lifecycle

```mermaid
flowchart TD
    Req[HTTP request + Idempotency-Key] --> Size{Body <= MaxRequestBodyBytes?}
    Size -- no --> R413[413 Payload Too Large]
    Size -- yes --> Hash[SHA-256 canonical fingerprint]
    Hash --> Reserve[Store.TryReserveAsync]
    Reserve -->|PayloadMismatch| R422[422 Unprocessable Entity]
    Reserve -->|ConflictInProgress| R409[409 Conflict + Retry-After]
    Reserve -->|Replay| Replay[Replay status + headers + body<br/>Idempotency-Replayed: true]
    Reserve -->|Acquired| Exec[Run handler with ResponseCaptureStream]
    Exec -->|5xx / 408 / 429 / exception| Release[Store.ReleaseAsync]
    Exec -->|Stream / SSE / oversized| Pass[Return uncached response]
    Exec -->|Cacheable status| Complete[Store.CompleteAsync]
```

## 2. Scoped key & fingerprint invariants

- **Storage key:** `sha256:<64-hex>` computed over `idemflow:v1|{scope}|{METHOD}|{path}|{clientKey}` — always 71 UTF-16 chars, fitting `NVARCHAR(200)` with zero truncation risk.
- **Canonical fingerprint:** length-prefixed SHA-256 over method, path, query string, content-type, sorted headers, and exact body bytes.

## 3. SQL Server 2012+ compliance

All DDL/DML exposed by `SqlServerIdempotencyStatements` avoids SQL Server 2016+ syntax (`CREATE OR ALTER`, `TRIM(`, `STRING_AGG`, `OPENJSON`, `DROP TABLE IF EXISTS`). TTL cleanup runs in chunked `DELETE TOP (@BatchSize)` batches indexed on `ExpiresUtc`.
