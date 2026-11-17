# HotWaterGas Backend (ASP.NET Core 8)

The ASP.NET Core 8 API for the HotWaterGas e-commerce platform. It owns
authentication, authorization, product data, persistence, and (in
Phase 3) the integration with the **HotWaterGas_AI** Python service for
AI-generated Vietnamese product descriptions.

The intended architecture is:

```
React Admin UI  →  ASP.NET Core 8 API  →  Python FastAPI (HotWaterGas_AI)  →  Google Gemini
```

ASP.NET Core remains the source of truth for admin authorization and
product data. The Python service handles AI generation only and never
touches the database.

---

## Requirements

* **.NET SDK 8.0.x** — pinned via `global.json` (`8.0.204` with
  `rollForward: latestMinor`, so any installed 8.0.x SDK satisfies it).
  Run the backend commands from **inside `HotWaterGas_BE`**, the directory
  `global.json` applies to; from the repository root the effective SDK is
  `10.0.301`, which is outside the pinned band.
* **PostgreSQL** connection configured via `ConnectionStrings__DefaultConnection`
  (see `.env.example`).
* A running **HotWaterGas_AI** Python service **only when AI
  description generation is enabled** (see below).

---

## Getting started

```bash
# 1. Restore
dotnet restore

# 2. Configure. Copy the template and fill in the placeholders, or export
#    the environment variables instead (they override the JSON files).
cp .env.example .env

# 3. Apply the database migrations.
#    The migrations live in the Repos project; the startup project is the
#    web API. This needs the EF Core CLI tool:
#      dotnet tool install --global dotnet-ef
dotnet ef database update \
  --project Repos/Repos.csproj \
  --startup-project HotWaterGas_BE/HotWaterGas_BE.csproj

# 4. Run the API
dotnet run --project HotWaterGas_BE/HotWaterGas_BE.csproj
```

The API listens on `http://localhost:5140` / `https://localhost:7140` per
`HotWaterGas_BE/Properties/launchSettings.json`. Swagger UI is served at
`/swagger` in Development only.

### Configuration files

| File | Purpose | Committed? |
| --- | --- | --- |
| `HotWaterGas_BE/appsettings.json` | Local development settings | **No** — git-ignored |
| `HotWaterGas_BE/appsettings.Production.json` | Production settings (live credentials) | **No** — git-ignored |
| `HotWaterGas_BE/appsettings.Production.json.template` | Sanitized production template | **Yes** |
| `.env.example` | Environment-variable template | **Yes** |

`appsettings.Production.json` holds live operational credentials and is
**never** committed. Copy `appsettings.Production.json.template` to
`appsettings.Production.json` and replace every `<REPLACE_ME>` placeholder,
or — preferably on Render/Docker — set the equivalent environment variables
in the platform dashboard and ship no config file at all.

### Running the tests

The test project is a self-hosted runner, not a VSTest project, so
`dotnet test` cannot discover it. Run it directly:

```bash
dotnet run --project HotWaterGas_BE.Tests -c Release
```

It is fully offline: no database, no network, no external services.

---

## Security

The following controls are active in this service.

| Control | Where |
| --- | --- |
| **BCrypt** password hashing | `Services/Implementations/AuthService.cs` |
| **SHA-256 at rest** for reset/refresh tokens | `Services/Implementations/AuthService.cs` |
| **JWT validation** — issuer, audience, lifetime and signing key all validated; 1-minute clock skew | `HotWaterGas_BE/Config/JwtSetupExtensions.cs` |
| **Security headers** — `X-Content-Type-Options`, `X-Frame-Options`, CSP, `Referrer-Policy`, `Permissions-Policy`, `Cache-Control: no-store` | `HotWaterGas_BE/Middleware/SecurityHeadersMiddleware.cs` |
| **HSTS** in non-Development | `HotWaterGas_BE/Program.cs` |
| **Rate limiting** — 10 req/min on login, register, refresh, verification and password reset; 30 req/min on the payment callback | `HotWaterGas_BE/Config/RateLimitingSetupExtensions.cs` |
| **Payment verification** — the payment status is read server-to-server from PayOS, and the amount is checked against the order total before an order is marked paid | `Services/Implementations/CheckoutService.cs` |
| **Upload validation** — content-type allow-list, size cap, server-generated public ID | `Services/Implementations/CloudinaryImageUploadService.cs` |
| **No SQL injection surface** — all data access goes through EF Core LINQ; no raw or concatenated SQL | `Repos/` |
| **Sanitized errors** — exception details are logged, never returned | `HotWaterGas_BE/Middleware/ExceptionHandlingMiddleware.cs` |
| **Non-root container** | `Dockerfile` |

### Configuration the app refuses to start without

The app fails fast rather than silently degrading, so a misconfigured
deployment is caught at startup instead of at the first request:

* `ConnectionStrings:DefaultConnection` — missing → throws
* `Jwt:Key` — missing or empty → throws
* `MailerSend:ApiToken` / `FromEmail` / `FromName` — any missing → throws
* `CORS:AllowedOrigins` — empty **in Production** → throws (in Development it
  falls back to the local frontend origins)

---

## Configuration

The backend reads configuration from `appsettings.json` and environment
variables. Environment variables use the standard ASP.NET Core `__`
delimiter to override nested JSON:

| Section / env var | Required for | Notes |
| --- | --- | --- |
| `ConnectionStrings__DefaultConnection` | Startup | Throws at startup if missing. |
| `Jwt__Key` / `Jwt__Issuer` / `Jwt__Audience` | Startup | JWT bearer auth. |
| `MailerSend__*` | Startup | Email delivery. |
| `Cloudinary__*` | At runtime | Image upload fails with 502 when missing. |
| `PayOS__*` | At runtime | Payment integration. |
| `Frontend__*` | At runtime | Payment redirect URLs. |
| `CORS__AllowedOrigins__*` | At runtime | Frontend CORS. |
| **`AI__Service__Enabled`** | AI route | Master switch. Defaults to `false`. |
| **`AI__Service__BaseUrl`** | AI route (when enabled) | Python service base URL, e.g. `http://127.0.0.1:8000`. |
| **`AI__Service__InternalToken`** | AI route (when enabled) | ASCII-only secret shared with the Python service. |
| **`AI__Service__TimeoutSeconds`** | AI route (when enabled) | 1–600 s. |
| **`AI__SteamSearch__Enabled`** | Steam search route | Feature switch for the Steam Store Search. Defaults to `false`. |
| **`AI__SteamSearch__TimeoutSeconds`** | Steam search route | 1–120 s. |

See `.env.example` for the full template.

---

## AI description translation

### Endpoint

```
POST /api/admin/products/generate-description
```

* Admin-only (`[Authorize(Roles = "Admin")]`).
* Does **not** save, publish, or update the product. The generated
  description is returned to the caller for human review.
* The English source text is retrieved from Steam by the Python service,
  so the request carries no description text.
* The compatibility route `POST /api/admin/products/generate-description-v3`
  is still accepted and invokes the same handler. It is hidden from the
  OpenAPI document and will be removed once the frontend has migrated.

### Request body

| Field | Required | Notes |
| --- | --- | --- |
| `productName` | yes | 1–200 characters. |
| `steamAppId` | no | Integer 1–2147483647. Asserted by the caller, never inferred from the name. |

The request body is forwarded to the Python service over HTTP. No
prices, Steam keys, customer data, or unrelated fields are
forwarded. The internal token is added as the `X-Internal-Token`
header on the server-to-server call; it is never logged and never
returned to the admin.

### Response body (success)

The response is a **translation**, not a verified fact set. It carries
the translated text, the deterministic Steam facts (release date,
platforms, PC system requirements) with their own verification states,
the description-source metadata, the warning collection, the evidence
index and the model metadata.

```json
{
  "schemaVersion": "3",
  "description": {
    "text": "Aurora's Echo là một trò chơi phiêu lưu khám phá vùng đất băng. ...",
    "language": "vi",
    "wordCount": 142,
    "withinTargetRange": true,
    "verification": { "status": "unverified", "evidenceIds": [] }
  },
  "releaseDate": { "value": "2024-05-01", "verification": { "status": "unverified" } },
  "platforms": { "values": ["Windows"], "verification": { "status": "unverified" } },
  "systemRequirements": { "minimum": { "os": { "value": null } }, "recommended": { "os": { "value": null } } },
  "descriptionSource": { "primaryField": "detailed_description", "blockCount": 4, "truncated": false },
  "warnings": [],
  "evidence": [],
  "model": { "provider": "ollama", "modelId": "gpt-oss:20b", "promptVersion": "v3" },
  "retrievedAt": "2026-01-01T00:00:00Z"
}
```

### Error responses

All errors return JSON `{ "message": "..." }` consistent with the rest
of the admin API. The mapping below is the **single source of truth**:

| HTTP | `message` | Cause |
| --- | --- | --- |
| 400 | `The AI description translation request is invalid.` | The admin sent an invalid `productName` or `steamAppId`. |
| 401 | (from JWT middleware) | Missing or invalid bearer token. |
| 403 | (from JWT middleware) | Non-admin caller. |
| 502 | `AI description translation service is not configured.` | Python internal token is missing or the .NET config does not match. |
| 502 | `AI description translation service is currently unavailable. Please try again later.` | Upstream 5xx or unknown error. |
| 503 | `AI description translation is currently disabled.` | `AI__Service__Enabled` is `false`. |
| 503 | `AI description translation service is currently unreachable. Please try again later.` | Connection refused / DNS / TLS error. |
| 503 | `AI description translation service is currently busy. Please try again later.` | Upstream returned 429 (rate limit). |
| 504 | `AI description translation service timed out. Please try again later.` | Upstream did not respond before the configured timeout. |

**No** internal token, API key, Python stack trace, raw upstream
response body, request body, or generated description is ever logged
or returned in an error response.

### How .NET authenticates to Python

Every request to `POST /internal/descriptions/generate` includes the
header:

```
X-Internal-Token: <AI__Service__InternalToken>
```

The Python service compares this header with its
`INTERNAL_SERVICE_TOKEN` using `hmac.compare_digest` (constant time).
A mismatch or a missing token is rejected with HTTP 500
(`internal_token_not_configured` or `unauthorized`) and mapped by the
.NET layer to a sanitised HTTP 502.

### Enabling / disabling safely

* `AI__Service__Enabled=false` (default) — the .NET admin
  endpoint returns HTTP 503 without contacting the Python service.
  All other product CRUD endpoints are unaffected.
* `AI__Service__Enabled=true` requires `BaseUrl` and
  `InternalToken` to be set; the application **fails closed** at
  request time (not at startup) if either is empty.
* The Python service must also have its own generation switch enabled
  and a valid Ollama model configured to actually return a
  translation. Either switch being off produces a sanitised
  HTTP 502/503.

### Running the Python service locally

The Python service is documented in `HotWaterGas_AI/README.md`. Quick
start:

```powershell
# From the repository root, with the venv activated
python -m pip install -r HotWaterGas_AI\requirements.txt
python -m uvicorn app.main:app --port 8000
```

Then point the .NET backend at it:

```ini
AI__Service__Enabled=true
AI__Service__BaseUrl=http://127.0.0.1:8000
AI__Service__InternalToken=<same secret as INTERNAL_SERVICE_TOKEN>
```

---

## What is intentionally NOT implemented

* No React UI changes.
* No real Ollama smoke test from .NET (the test must be performed
  manually against the Python service).
* No automatic saving or publishing of generated descriptions.
* No regeneration loops. One provider call per request.
* No CORS changes. The frontend continues to call .NET exactly as it
  does today.
* No database migrations.

---

## Project layout

```
HotWaterGas_BE/
├── .env.example
├── Dockerfile
├── global.json                  # pins .NET SDK 8.0.204
├── HotWaterGas_BE.sln
├── HotWaterGas_BE/              # ASP.NET Core 8 web host
│   ├── Program.cs
│   ├── Controllers/
│   │   ├── AdminProductsController.cs
│   │   ├── AdminProductAiDescriptionController.cs   # canonical + legacy alias route
│   │   ├── AdminProductSteamSearchController.cs
│   │   └── ...
│   ├── Middleware/ExceptionHandlingMiddleware.cs
│   ├── Config/JwtSetupExtensions.cs
│   ├── Config/AiServiceSetupExtensions.cs
│   └── appsettings.json
├── Repos/                       # EF Core data layer
│   ├── Models/
│   ├── Migrations/
│   └── ...
└── Services/                    # business logic, DTOs, options
    ├── DependencyInjection.cs
    ├── DTOs/
    │   ├── AdminAiDescriptionDtos.cs            # the AI description wire contract
    │   ├── ProductAiDescriptionOptions.cs       # canonical "Ai:Service" options
    │   ├── ProductAiDescriptionV3Options.cs     # transitional legacy section holder
    │   ├── ProductAiDescriptionV2Options.cs     # transitional legacy section holder
    │   ├── ProductCatalogDtos.cs
    │   ├── FrontendApiDtos.cs                # AdminProductUpsertRequest lives here
    │   └── ...
    ├── Interfaces/
    │   ├── IProductAiDescriptionService.cs   # the single AI description contract
    │   ├── IAdminProductService.cs
    │   └── ...
    └── Implementations/
        ├── ProductAiDescriptionService.cs   # the single AI description implementation
        ├── AdminProductService.cs
        ├── MailerSendEmailService.cs         # template for HttpClient registration
        └── ...
```
