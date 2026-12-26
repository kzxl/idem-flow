# Changelog

All notable changes to this project are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.0] - 2026-12-26

Initial public release.

### Added

- `IdemFlow.Abstractions` (`netstandard2.0`, zero dependencies): `IIdempotencyStore`, `IdempotencyRecord`, `IdempotencyStatus`, `ReservationOutcome`, `ReservationResult`, `IRequestFingerprintProvider`, `IdempotentRequestDescriptor`, `IdempotencyOptions`.
- `IdemFlow.Core` (`netstandard2.0`; `net8.0`; `net9.0`): `ScopedKeyBuilder` (fixed-length SHA-256 scoped key), `Sha256RequestFingerprintProvider`, `InMemoryIdempotencyStore`, `IdemDiagnostics` (`ActivitySource`/`Meter` named `"IdemFlow"` on `net8.0+`).
- `IdemFlow.SqlServer` (`netstandard2.0`; `net8.0`; `net9.0`): SQL Server 2012+ `SqlServerIdempotencyStore`, `SqlServerIdempotencyStatements`, `SqlServerIdempotencyOptions`, `SqlIdentifier`, explicit column length checks, race-safe `2627`/`2601` handling, and chunked `DELETE TOP (@BatchSize)` TTL purge.
- `IdemFlow.AspNetCore` (`net8.0`; `net9.0`): `AddIdemFlow()`, `IdemFlowBuilder`, `UseIdemFlow()`, `IdempotencyMiddleware`, `[Idempotent]`, `IdempotencyEndpointFilter` (`WithIdempotency()`), `IdempotencyExecutor`, `ClaimsIdempotencyScopeResolver`, `ResponseCaptureStream`, `IdemPruneBackgroundService`.
- Offline `TestHost` + FakeAdo unit test suite (`IdemFlow.UnitTests`), runnable `IdemFlow.Sample`, MIT license, CPM, SourceLink `.snupkg`, and GitHub Actions CI/release workflows.
