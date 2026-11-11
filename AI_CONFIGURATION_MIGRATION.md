# AI Service Configuration — Migration Guide

**Step 3 — Consolidate the .NET AI service configuration.**

This document explains the migration from the previous per-generation
configuration sections to the single canonical `Ai:Service` section.

> **No secret value appears in this document.** Every key name below was
> established from the C# source (the options classes and the
> dependency-injection registrations). The protected `appsettings.json` and
> `appsettings.Production.json` files were **not** opened, read, parsed,
> copied or modified, and no value from them is reproduced here.

---

## 1. What changed

The AI description generation (v3) and the Steam Store Search talk to the
**same** HotWaterGas_AI Python service and therefore to the **same**
credential. Before this step they reached for the configuration through
different sections, which meant several places to rotate the internal
token, several places to leak it, and a way for the two integrations to
disagree about which Python instance they address.

Now there is **one** neutral options model:

| Item | Value |
| --- | --- |
| Options class | `ProductAiDescriptionOptions` |
| Configuration section | `Ai:Service` |
| Environment-variable prefix | `AI__Service__` |
| Namespace | `Services.DTOs` |

The Steam Store Search keeps its own feature-specific options class,
`ProductSteamSearchOptions`, because its enable switch and its bounded
timeout are properties of *that feature*, not of the connection.

---

## 2. Old-to-new key migration table

### 2.1 Shared connection — now in `Ai:Service`

| Old key | New key | Notes |
| --- | --- | --- |
| `Ai:DescriptionV3:Enabled` | `Ai:Service:Enabled` | Master switch for the AI path. |
| `Ai:DescriptionV3:BaseUrl` | `Ai:Service:BaseUrl` | Base URL of the Python service. |
| `Ai:DescriptionV3:InternalToken` | `Ai:Service:InternalToken` | Shared secret for the `X-Internal-Token` header. |
| `Ai:DescriptionV3:TimeoutSeconds` | `Ai:Service:TimeoutSeconds` | Upstream timeout, in seconds. |
| `Ai:DescriptionV2:BaseUrl` | `Ai:Service:BaseUrl` | The v2 section was the *de facto* shared connection; it is now the legacy fallback. |
| `Ai:DescriptionV2:InternalToken` | `Ai:Service:InternalToken` | As above. |

**Environment-variable equivalents** (`__` is the standard ASP.NET Core
configuration delimiter):

| Old environment variable | New environment variable |
| --- | --- |
| `AI__DescriptionV3__Enabled` | `AI__Service__Enabled` |
| `AI__DescriptionV3__BaseUrl` | `AI__Service__BaseUrl` |
| `AI__DescriptionV3__InternalToken` | `AI__Service__InternalToken` |
| `AI__DescriptionV3__TimeoutSeconds` | `AI__Service__TimeoutSeconds` |
| `AI__DescriptionV2__BaseUrl` | `AI__Service__BaseUrl` |
| `AI__DescriptionV2__InternalToken` | `AI__Service__InternalToken` |

### 2.2 Settings that stay where they are

| Key | Status | Why |
| --- | --- | --- |
| `Ai:SteamSearch:Enabled` | **Unchanged** | The Steam feature's own .NET-side switch. It is not the AI generation switch. |
| `Ai:SteamSearch:TimeoutSeconds` | **Unchanged** | A Steam lookup is a fast, bounded call (clamped to 1–120 s). It has its own budget. |
| `Ai:DescriptionV2:Enabled` | **Ignored** | The v2 implementation was retired. The key is still tolerated in configuration, but nothing reads it. |
| `Ai:DescriptionV2:TimeoutSeconds` | **Ignored** | As above — the v2 draft budget no longer has an owner. |
| `Ai:Description:*` | **Obsolete** | The v1 implementation was retired and its options type was deleted. The key is tolerated in configuration but no longer read. |

The v2 and v3 sections are **not** removed from the fallback chain: their
`BaseUrl` and `InternalToken` are still consulted as the last-resort
fallbacks, so a deployment that has not migrated yet keeps working
unchanged.

### 2.3 Which settings are shared, and which are not

| Setting | Shared by AI generation and Steam Search? | Where it lives |
| --- | --- | --- |
| `BaseUrl` | **Yes** | `Ai:Service` |
| `InternalToken` | **Yes** | `Ai:Service` |
| `Enabled` (AI generation) | **Yes** | `Ai:Service` |
| `TimeoutSeconds` (AI generation) | **Yes** | `Ai:Service` |
| `Enabled` (Steam Search) | **No** | `Ai:SteamSearch` |
| `TimeoutSeconds` (Steam Search) | **No** | `Ai:SteamSearch` |

The Steam Search reads the shared `BaseUrl` and `InternalToken` from
`Ai:Service`, and keeps its own `Enabled` and `TimeoutSeconds` in
`Ai:SteamSearch`.

---

## 3. Deterministic precedence

While the legacy sections are still read, the resolution is **per setting**
and fully deterministic. For each setting independently, the first section
that supplies a value wins:

| Setting | Resolution order |
| --- | --- |
| `Enabled` | `Ai:Service` → `Ai:DescriptionV3` |
| `BaseUrl` | `Ai:Service` → `Ai:DescriptionV3` → `Ai:DescriptionV2` |
| `InternalToken` | `Ai:Service` → `Ai:DescriptionV3` → `Ai:DescriptionV2` |
| `TimeoutSeconds` | `Ai:Service` → `Ai:DescriptionV3` |

Rules:

* The canonical `Ai:Service` section always wins when it supplies a value.
* A string key that is **present but blank** counts as *not supplied*, and
  the walk continues to the next section.
* A boolean or integer key that is **present** counts as supplied, so an
  explicit `Enabled=false` in `Ai:Service` really does switch the feature
  off.
* A value that cannot be parsed is treated as *not supplied*; the
  application still starts, and a misconfigured deployment fails closed at
  request time with a controlled HTTP 503.

### Why `Ai:DescriptionV2` does not supply `Enabled` or `TimeoutSeconds`

Those two are a **feature switch** and a **feature budget**, not properties
of the connection. `Ai:DescriptionV2:Enabled` and
`Ai:DescriptionV2:TimeoutSeconds` belonged to the retired v2 generation
endpoint. Letting the v2 section switch the current path on, or set its
budget, would couple an independent feature slice to the shared
connection — exactly the coupling this consolidation removes. The v2
section therefore contributes only the **connection** values: the base URL
and the token.

---

## 4. Operator migration procedure

The migration is **optional and non-breaking**: a deployment that changes
nothing keeps working exactly as before, because the legacy sections are
still read as fallbacks.

### 4.1 Local development (`appsettings.Development.json` or user secrets)

1. Add an `Ai` → `Service` section with the four shared keys.
2. Copy the values from the `Ai:DescriptionV3` section (or from
   `Ai:DescriptionV2` if the v3 section was never configured). **Move** the
   token value across — do not keep two copies.
3. Leave `Ai:SteamSearch` as it is. It needs no changes.
4. Restart the backend and confirm the admin AI endpoints still respond.

### 4.2 Production (environment variables on the host)

1. Add the four new variables on the host, using the same values that the
   old variables currently carry:

   ```text
   AI__Service__Enabled=true
   AI__Service__BaseUrl=<same value as the old AI__DescriptionV3__BaseUrl>
   AI__Service__InternalToken=<same value as the old AI__DescriptionV3__InternalToken>
   AI__Service__TimeoutSeconds=<same value as the old AI__DescriptionV3__TimeoutSeconds>
   ```

   Use your host's own secret store for the token. Do not paste the token
   into a ticket, a chat message or a shell history.
2. **Remove** the old `AI__DescriptionV3__*` variables in the same
   deployment window, once the new ones are in place. The precedence rules
   mean the new variables win even if the old ones are still present, but
   leaving both means two places to rotate the token.
3. Keep `AI__SteamSearch__*` unchanged.
4. `AI__Description__*` (the retired v1 variables) and
   `AI__DescriptionV2__*` are no longer read by any endpoint. They can be
   removed from the host at the operator's convenience — they are already
   inert.

### 4.3 Verification checklist

| Check | Expected result |
| --- | --- |
| `Ai:Service` absent entirely | The AI endpoints return HTTP 503 with the feature-disabled message; nothing else breaks. |
| `Ai:Service` present with `Enabled=false` | HTTP 503 with the feature-disabled message; no upstream call is attempted. |
| `Ai:Service` present and enabled | The admin AI endpoint reaches the Python service. |
| Steam Search | Behaviour unchanged; it uses `Ai:Service` for the connection and `Ai:SteamSearch` for its own switch and timeout. |
| The retired v1 and v2 endpoints | Gone. Requests to them return HTTP 404. The v3 route alias still works and invokes the same handler as the canonical route. |

### 4.4 Rotating the internal token

After the migration there is exactly **one** place to rotate the token:
`Ai:Service:InternalToken` (or `AI__Service__InternalToken`).

The token must be changed on the Python side at the same time, because it
must match the Python service's `INTERNAL_SERVICE_TOKEN`. Rotate it in a
maintenance window and restart both processes.

---

## 5. What was *not* changed

* No endpoint route, request shape or response shape was changed on the
  canonical path. The canonical route is `POST /api/admin/products/generate-description`;
  the previous `generate-description-v3` route is retained as a
  compatibility alias that invokes the same handler and is hidden from
  the OpenAPI document.
* No Python file was modified; the Python API contract is untouched.
* No prompt, LLM, model or provider behaviour was changed.
* The internal token is still never logged, never returned in an API
  response, and never exposed to the frontend.
* The protected `appsettings.json` and `appsettings.Production.json` files
  were neither read nor modified.

### Retired in the consolidation step

* The v1 implementation (controller, service, DTOs, options type) was
  deleted. Its Python endpoint no longer exists.
* The v2 implementation (controller, service, DTOs, lookup resolver) was
  deleted. Its Python endpoint no longer exists.

Both retired slices sent request shapes that the current Python contract
rejects, so they could not have produced a description anyway. The
`Ai:DescriptionV2` and `Ai:DescriptionV3` configuration sections are
retained **only** as connection fallbacks.

---

## 6. Transitional status

Both the `ProductAiDescriptionV3Options` alias and the legacy section
read are **transitional compatibility measures**. They exist so the
migration can be done incrementally rather than as a big-bang edit.

They must not become permanent reasons to keep the previous
configuration shape. The target state remains:

* one neutral options class — `ProductAiDescriptionOptions`;
* one canonical configuration section — `Ai:Service`;
* one AI implementation;
* one public route — `POST /api/admin/products/generate-description`.

The legacy sections, the v3 alias and the `generate-description-v3`
compatibility route can be removed in a later step, once every deployment
has migrated and the frontend has moved to the canonical route.
