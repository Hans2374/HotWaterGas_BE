# HotWaterGas_BE.Tests

Offline automated tests for the backend: the AI description translation
integration, the admin Steam Store Search, and the asynchronous AI
generation job lifecycle (job persistence and state machine, worker
lifecycle, drain and cancellation, the SignalR hub and notifications, job
routing and configuration, and the S7 retention cleanup).

## Running the tests

The project is a **self-hosted console runner**, not a VSTest project.
Run it with `dotnet run`:

```powershell
# From inside HotWaterGas_BE, so that global.json's pinned SDK band applies.
cd C:\Users\Admin\Desktop\HotWaterGas\HotWaterGas_BE
dotnet run --project ".\HotWaterGas_BE.Tests\HotWaterGas_BE.Tests.csproj"
```

The process prints a per-test pass/fail report and exits with:

| Exit code | Meaning |
| --- | --- |
| `0` | Every test passed. |
| `1` | At least one test failed. |

This makes it usable as a CI gate:

```powershell
cd C:\Users\Admin\Desktop\HotWaterGas\HotWaterGas_BE
dotnet run --project ".\HotWaterGas_BE.Tests\HotWaterGas_BE.Tests.csproj"
if ($LASTEXITCODE -ne 0) { throw "Backend tests failed." }
```

To build only:

```powershell
cd C:\Users\Admin\Desktop\HotWaterGas\HotWaterGas_BE
dotnet build ".\HotWaterGas_BE.Tests\HotWaterGas_BE.Tests.csproj"
```

### The SDK pin

`HotWaterGas_BE/global.json` pins SDK `8.0.204` with
`rollForward: latestMinor`, so any installed **8.0.x** SDK satisfies the
pin. The installed SDKs are:

| SDK | Role |
| --- | --- |
| `8.0.427` | **Satisfies** the `8.0.204` pin. The effective SDK when the working directory is inside `HotWaterGas_BE`. |
| `10.0.301` | Outside `global.json`'s scope. The effective SDK at the **repository root**. |

Run the backend commands from **inside `HotWaterGas_BE`**. That is the
directory `global.json` applies to, so the pinned `8.0.x` band is the one
that builds the solution. Running from the repository root (`HotWaterGas\`)
instead resolves to SDK `10.0.301`, which is **not** the pinned band.

Verify which SDK is in effect before trusting a build:

```powershell
cd C:\Users\Admin\Desktop\HotWaterGas\HotWaterGas_BE
dotnet --version        # -> 8.0.427
```

The projects target `net8.0`, and the `8.0.28` and `8.0.33` runtimes and
targeting packs are installed.

`global.json` is deliberately **not** modified to work around this.

## Why this is not xUnit

The Phase 3.6F Stage D specification asks for an xUnit test project but
also forbids external package downloads when the required packages are
not available offline.

They are not available offline. Every local NuGet source was checked:

| Source | Test packages found |
| --- | --- |
| Sandbox NuGet cache (131 packages) | none |
| Visual Studio shared package folder | none |
| User global packages folder | none |
| .NET SDK fallback / library-packs folders | none |

`xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`, MSTest,
NUnit, and every mocking library (Moq, NSubstitute, FluentAssertions)
are absent. The only source is nuget.org, which is reachable from this
machine but is an external download.

So the project has **zero `PackageReference` entries**. It references
only the production projects, plus a `FrameworkReference` to
`Microsoft.AspNetCore.App` (a shared framework, not a package) because
the controller under test lives in the web project.

This runner is deliberately small: explicit registration, a handful of
assertions, per-test reporting, and a non-zero exit code on failure. It
is **not** a general-purpose framework.

**If the offline situation changes**, this project can be replaced by a
standard xUnit project without rewriting the tests. Each test is a plain
method that throws on failure, so the bodies port over directly; only
the `[Fact]` attributes and the runner entry point need to change.

## What is covered

| Area | File | Notes |
| --- | --- | --- |
| Options | `OptionsTests.cs` | Disabled by default, timeout defaults and bounds, canonical `Ai:Service` section, legacy section-holder separation. |
| DTO contract | `DtoContractTests.cs` | Snake-case request serialization, null omission, the minimal two-field request, the full nested response (description-source block, warnings, evidence, model metadata, retrieval timestamp), unknown-code round-trip, and separation from the retired v1/v2 response types. |
| AI description HTTP client | `ServiceTests.cs` | Fake `HttpMessageHandler` only. Fail-closed behaviour, legacy-section fallback for the base URL and token, header isolation, request validation, the full Python-status mapping (400/401/404/409/413/422/429/500/502/503/504), sanitized errors, timeout vs. caller cancellation. |
| AI description controller | `ControllerTests.cs` | Canonical route and the OpenAPI-hidden compatibility alias route, Admin-role metadata, validation order, disabled short-circuit, request mapping, full payload pass-through, cancellation forwarding, and the absence of any database dependency or write. |
| Steam search | `SteamSearchTests.cs` | The admin Steam Store Search integration: options (no credential, disabled by default, bounded timeout), DTO contract (snake_case toward Python, camelCase toward the browser), the HTTP client (fixed route, header isolation, no JWT forwarding, sanitized errors, 400/429/502/503/504 mapping, malformed and unexpected bodies, timeout vs. caller cancellation), the controller (route, Admin role, no `DbContext` dependency, no persistence path), and isolation from the description-generation integration. |
| Decoupling | `ControllerDecouplingTests.cs` and `DecouplingTests.cs` | The description controller takes no retired dependency and activates with **no** legacy configuration present; the retired routes are absent; the compatibility alias route is present; no secret exposure; DI-container-level activation proof. |
| AI service configuration | `AiServiceOptionsTests.cs` | The consolidated neutral model `ProductAiDescriptionOptions` and its canonical `Ai:Service` section: binding, the enabled/disabled behaviour, base-URL handling, internal-token handling (compared, never printed), timeout bounds, the deterministic per-setting precedence against the transitional legacy sections, the DI registrations (registered exactly once, shared by the description and Steam Search clients, Steam-specific timeout kept separate), and the retirement of the v1 options type. |
| JWT challenge | `JwtChallengeTests.cs` | The production JWT bearer pipeline, booted as a real in-process Kestrel host: an expired token, a tampered token, a request with no `Authorization` header, and a valid token. |
| AI generation job persistence | `AiGenerationJobPersistenceTests.cs` | The job entity and its schema: the column set, the CHECK constraints, the indexes, and the ownership of the `Users` relationship. |
| AI job configuration | `AiGenerationJobOptionsTests.cs` | The `Ai:Job` section: defaults, clamping, the master/subordinate effective-switch truth table, and that the AI job switch never disables Steam search. |
| Failure classification | `AiFailureClassificationTests.cs` | The upstream-failure classifier: the permanent/transient split, the envelope code, the status fallback, and the retry-versus-fail decision. |
| Job API DTO contract | `JobDtoContractTests.cs` | The job API's request and response shapes, and their separation from the retired v1/v2 DTO types. |
| AI job routing | `AiGenerationJobRoutingTests.cs` | The job controller's routes, its Admin-role requirement, and the absence of the retired synchronous generation endpoint. |
| Worker lifecycle | `AiGenerationWorkerLifecycleTests.cs` | The worker's claim loop, the single global slot, the retry and backoff, the upstream call's own budget, and the shutdown drain. |
| Worker drain lifecycle | `AiGenerationWorkerDrainTests.cs` | The graceful-drain path: the drain token is separate from the host stopping token, the drain completes or times out, and the terminal write precedes the slot release. |
| AI generation hub | `AiGenerationHubTests.cs` | The SignalR hub: Admin-only authorization, the server-derived group identity, the minimal notification payload, and the hub-path-only query-token behaviour. |
| AI generation notifications | `AiGenerationNotificationTests.cs` | That a notification is published only after a successful persistence, and that a failed notification changes neither the persisted state nor the worker's continuation. |
| Retention cleanup | `AiGenerationJobCleanupTests.cs` | The S7 retention sweep: the eligibility predicate, the `NextAttemptAt IS NULL` protection, and the scoped-lifetime claim. |
| Job state machine | `JobStateMachineTests.cs` | The legal and illegal job transitions, the terminal-never-reactivates invariant, and each transition's column side effects. |
| Worker cancellation | `AiGenerationWorkerCancellationTests.cs` | Queued cancellation never reaches upstream, the terminal cancellation write precedes the slot release, and an aborted upstream call is a shutdown rather than a retry. |

## The JWT challenge tests

`JwtChallengeTests.cs` is the only file in this project that starts a web
server. It boots a real in-process Kestrel host on an ephemeral
loopback port, wired with the production
`JwtSetupExtensions.AddJwtAuthentication` call, and then talks to it
over real HTTP.

A real host is used deliberately. The regression being locked down is a
*transport-level* symptom, not just a wrong status code. When an
expired token reaches `OnAuthenticationFailed`, that handler writes the
JSON error body, which starts the response. The challenge that follows
must therefore be marked as *handled*. Otherwise the default challenge
handler assigns `Response.StatusCode` on a response that has already
started, Kestrel throws `StatusCode cannot be set because the response
has already started.`, and the client observes a dropped connection
instead of the 401 that was already written.

A stubbed HTTP context could only ever assert the status code; it could
not reproduce the aborted connection. The mutation check below confirms
the test is not vacuous: removing the single `context.HandleResponse()`
call from the production handler makes the expired-token and
tampered-token tests fail with `HttpRequestException: Error while
copying content to a stream.` — the dropped connection, reproduced.

The host binds `127.0.0.1` on an OS-assigned port only. No external
network, no database, and no other service is contacted.

### The two accepted failures

Two of the tests in this file **currently fail**, and have done so since
before the asynchronous AI generation work began:

```
FAIL  an expired token yields a 401 JSON body and the connection is not dropped
      HttpRequestException: Error while copying content to a stream.
FAIL  a tampered token yields INVALID_TOKEN and the connection is not dropped
      HttpRequestException: Error while copying content to a stream.
```

**Cause.** These two tests exercise the **non-hub** header-token path. On
that path `OnAuthenticationFailed` writes the JSON error body, which
*starts* the response, and then calls `context.NoResult()`. `NoResult()`
suppresses the challenge but does **not** mark the challenge as handled, so
the framework's challenge handler still assigns `Response.StatusCode` on a
response that has already started. Kestrel rejects that with *"StatusCode
cannot be set because the response has already started."*, and the client
observes a dropped connection — exactly the symptom
`HttpRequestException: Error while copying content to a stream.` reports.

**Impact.** The failure is confined to the **response transport** on the
non-hub path: the 401 status and the JSON error body are written, but the
client sees the connection dropped instead of receiving them. It does not
affect authentication decisions, the hub path, or any other route.

**Status.** These are the two **accepted baseline failures**. The suite's
result is therefore **483 tests — 481 passed, 2 failed** — and the runner
exits `1`. They are deterministic, not flaky. The hub path does **not**
have this defect: `OnAuthenticationFailed` parks the failure in
`HttpContext.Items` and `OnChallenge` writes it exactly once with
`HandleResponse()`, and the hub-path tests for an invalid and an expired
query token both pass with a clean 401.

## Test isolation

The test project must never see the real production configuration. Two
independent mechanisms enforce this.

### 1. Production config is never copied into the test output

The web project uses `Microsoft.NET.Sdk.Web`, whose SDK props implicitly
mark `appsettings*.json` as `Content` with
`CopyToOutputDirectory=PreserveNewest`. Since .NET SDK 17.0 those content
items copy **transitively** through a `ProjectReference`, so the web
project's `appsettings*.json` files would otherwise land in this project's
output directory, carrying live operational configuration (database
connection strings, Cloudinary credentials, the real JWT signing key).

`HotWaterGas_BE.Tests.csproj` therefore has a
`_RemoveProductionConfigFromTestOutput` target that prunes **every file
whose name begins with `appsettings`** from the item set that is copied to
the output directory. That covers `appsettings.json`,
`appsettings.Production.json`, and any future environment-specific file
such as `appsettings.Staging.json`. The comparison is case-insensitive, so
`Appsettings.json` is excluded too.

Required build outputs are **not** affected. The application assemblies,
the dependency manifests (`deps.json`), the runtime configuration files
(`runtimeconfig.json`) and the apphost executables are all copied through
different mechanisms and remain in place, so the test project still builds
and runs against the real production assemblies.

> `ExcludeAssets="content"` on the `ProjectReference` does **not** work
> here — it filters NuGet assets, not transitive `Content` items.

To verify:

```powershell
Get-ChildItem "HotWaterGas_BE\HotWaterGas_BE.Tests\bin\Debug\net8.0" -Filter "appsettings*.json"
# -> no output
```

### 2. The test host's configuration isolation

ASP.NET Core keeps **two distinct configuration containers**. They must not
be conflated, so each is described separately below.

#### 2a. Application configuration sources

`builder.Configuration` — the same instance as `app.Configuration` after
`Build()` — is the **application** configuration. This is where
`ConnectionStrings`, `Cloudinary` and `Jwt:*` live.

`WebApplication.CreateBuilder()` populates it with JSON configuration
files, user secrets (development only), environment variables and
command-line arguments. `JwtChallengeTests.JwtServer.StartAsync` then
calls `builder.Configuration.Sources.Clear()`, which empties that source
list, and installs exactly one in-memory source in its place.

The result: the application configuration contains **only** the four
test-only `Jwt:*` settings. No file-based source and no application-level
environment-variable source remains.

#### 2b. Host-level configuration sources

The **host** configuration container (`IHost.Configuration`) is separate
from the application configuration, and it is populated from
`ASPNETCORE_`-prefixed and `DOTNET_`-prefixed environment variables and
from the command line.

`builder.Configuration.Sources.Clear()` does **not** clear it, and this
project does not attempt to. That is safe, and the reason is worth stating
plainly: the host container carries host plumbing (Kestrel, logging,
diagnostics), **not** application settings. It cannot introduce a database
connection string, a Cloudinary credential, a Google OAuth credential or a
JWT signing key into the application configuration.

It also cannot override the test's explicit choices:

* the environment name is set explicitly to `Testing` via
  `WebApplicationOptions`, and an `ASPNETCORE_ENVIRONMENT` variable does
  not change it;
* the JWT signing key comes from the in-memory source and cannot be
  overridden through an environment variable.

#### 2c. The explicit in-memory test configuration

The single source installed by the test host holds exactly four settings:

| Key | Purpose |
| --- | --- |
| `Jwt:Key` | The dedicated synthetic test signing key. |
| `Jwt:Issuer` | The test issuer. |
| `Jwt:Audience` | The test audience. |
| `Jwt:AccessTokenExpiryMinutes` | Token lifetime for the test host. |

The host then asserts its own isolation before serving a single request:

* the environment name is `Testing`;
* the application configuration contains **no** `ConnectionStrings*`,
  `Cloudinary*` or `Authentication:Google*` key;
* the enumeration is **not** vacuous — `Jwt:Key` and `Jwt:Issuer` must be
  present, so the negative checks above actually mean something;
* the strictest check of all — the application configuration contains
  **nothing** beyond `Jwt:*` and the bare `Jwt` section node. Any other key
  (a leaked connection string, a leaked application-level environment
  variable) fails the test.

Only offending **key names** are ever reported, never values, so nothing
sensitive can leak into the test output through these assertions.

#### Verified by experiment

The guarantee above is backed by injection experiments, not only by
inspection. The test suite was run with hostile environment variables
injected into the process; in every case the whole suite passed and no
injected value reached the application configuration:

| Injected variable | Class | Result |
| --- | --- | --- |
| `ConnectionStrings__Default`, `Cloudinary__ApiKey`, `Authentication__Google__ClientId` | application env-var source | all pass — no leak |
| `ASPNETCORE_ConnectionStrings__Default`, `ASPNETCORE_Cloudinary__ApiKey` | host env-var source | all pass — no leak |
| `DOTNET_ConnectionStrings__Default`, `DOTNET_Cloudinary__ApiKey` | application env-var source | all pass — no leak |
| `ASPNETCORE_ENVIRONMENT=Production` | host env-var source | all pass — environment name stayed `Testing` |
| `Jwt__Key=OVERRIDDEN-BY-ENV-VAR` | application env-var source | all pass — test signing key unchanged |

These injection experiments were last executed against the suite as it
stood at that time, so the table above is a record of that run rather
than a claim about the current suite size. The current suite size is
**483 tests** (21 suites; 481 pass, and the 2 accepted JWT challenge
failures are described under
[The JWT challenge tests](#the-jwt-challenge-tests)).

The guarantee does **not** rest on that experiment alone. The isolation
guard `AssertNoProductionConfiguration` runs on **every** invocation of
the suite — it asserts that the application configuration contains no
`ConnectionStrings*`, `Cloudinary*` or `Authentication:Google*` key, that
the enumeration is not vacuous (`Jwt:Key` and `Jwt:Issuer` must be
present), and that nothing beyond `Jwt:*` is present at all. A leaked
connection string therefore fails the suite directly, on every run, at
whatever size the suite currently has.

This does **not** prove that every conceivable host-level source is absent.
It proves the specific guarantee that matters: the JWT test host loads no
real application settings, no production secrets, no database connection
strings and no operational credentials, and it signs and validates tokens
with the dedicated test key only.

## Known limitations

These are real gaps, stated plainly rather than papered over.

1. **The controller is not integration-tested against a database.**
   `Microsoft.EntityFrameworkCore.InMemory` and the SQLite provider are
   both unavailable offline, so the controller tests use a
   `HotWaterGasDBContext` with **no provider configured**. In that state
   EF Core refuses to execute a query, which turns each lookup into a
   precise probe: if the controller tries to read the database, the call
   throws instead of silently returning no rows.

   What this **does** verify: validation order, the disabled-feature
   short-circuit (no lookup, no upstream call), upstream-call gating, and
   the absence of any write.

   What this **does not** verify: the names a real query would return.
   The description-generation path does not read the database at all — the
   English source is retrieved from Steam by the Python service — so there
   is no lookup wiring to exercise for it.

2. **Authorization is verified as metadata, not as enforced behavior.**
   The tests assert the `[Authorize(Roles = "Admin")]` attribute and its
   effective role on the description-generation actions. They do **not**
   prove the middleware rejects a non-admin request, because that would
   require spinning up the host with JWT configuration.

   `JwtChallengeTests` closes part of this gap for the bearer layer
   itself: it proves that the middleware *does* reject an invalid token
   with a clean 401 and a JSON body. It does not test the role check —
   a token that carries `role=Admin` but is otherwise valid is only used
   to show that a well-formed token is accepted, never to show that a
   wrong role is rejected.

3. **The middleware is not exercised.** `ExceptionHandlingMiddleware` is
   verified by reading the production code, not by a test. Its
   behaviour (including the 403 → 401 `INSUFFICIENT_PERMISSIONS`
   conversion) is unchanged by this stage.

4. **The retired v1 and v2 implementations are not re-tested here.**
   They were deleted together with the Python endpoints they targeted,
   because the current Python contract rejects their request shapes. The
   test suite pins their **absence**: the retired routes, DTO types,
   service types and options types must not come back.

5. **The generated SQL is not asserted here.** That check was performed
   during Stage C verification; it is not repeated in this suite.

6. **The decoupling test proves container activation, not a live HTTP
   request.** `ControllerDecouplingTests` and `DecouplingTests` build a
   real `ServiceProvider` that mirrors the registrations in `Program.cs`,
   and show that the description controller resolves with no legacy
   configuration present. They do **not** start the ASP.NET host, so they
   do not prove that a live HTTP POST to
   `/api/admin/products/generate-description` returns 503 rather than
   500. That would require booting the host with authentication
   configured, which this offline project cannot do.
   The activation path it covers — controller construction and its
   dependency graph — is the exact path that was failing before the
   consolidation.

7. **The JWT challenge tests cover the bearer pipeline only.** They boot
   a real host, but that host registers the production authentication
   wiring and a single trivial protected endpoint. It does **not** mount
   the application's controllers, middleware, or database. The tests
   therefore prove the bearer challenge behaviour and nothing about how
   the application's own endpoints compose with it.

## Guarantees

Every test in this project is fully offline:

* No **external** socket is opened. The HTTP client always uses
  `FakeHttpMessageHandler`, except in `JwtChallengeTests`, which starts
  a real Kestrel host bound to `127.0.0.1` on an OS-assigned port and
  talks to it over loopback. Nothing outside the machine is contacted.
* No database is contacted. The context has no provider, so any query
  would throw rather than connect.
* No application, Python service, Ollama, or Gemini instance is started.
* No real configuration or credential is used. The internal token in the
  fixtures is a synthetic literal (`synthetic-internal-token-for-tests`),
  and the JWT signing key used by the challenge tests is a synthetic
  literal defined in the test file. The production `appsettings*.json`
  files are neither copied into this project's output directory nor read
  by any test host — see [Test isolation](#test-isolation).
* No request or response body is logged.
