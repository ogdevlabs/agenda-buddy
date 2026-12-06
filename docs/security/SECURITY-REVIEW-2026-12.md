# Security review and hardening — December 2026

A full review of every service, the Gateway, the AppHost, the infrastructure and the CI workflows. Each finding was
checked by reading the code, then fixed with a regression test. This document records what was found, what changed,
and what is still open.

Out of scope because it is already tracked: the committed Atlas credential (`docs/issues/ISSUE-002-atlas-credential-rotation.md`).

## Findings and remediation

Severity is stated for a deployed environment. **Fixed** means the fix shipped with a test that fails without it.

### High

| # | Finding | Remediation | Guarded by |
|---|---|---|---|
| H1 | **Any caller could cancel any appointment.** `DELETE /booking/appointments/` checked ownership against emails in the *body*, then cancelled the body's `identifier`. A stranger who named themselves cancelled a victim's appointment via the provider path: no 24 h notice, payment released. | Authorised against the **stored** appointment's two parties. Who cancelled is derived from the token, and the body's emails are ignored. | `BookingOwnershipTest`, `CancelAppointmentCommandHandlerTest` |
| H2 | **Any caller could move any appointment.** `PUT /booking/appointments/` had the same body-email guard, with no working-hours or overlap check. | Only the stored appointment's provider may move it. The move now gets the same working-hours, overlap, past-time and terminal-status checks as booking. | `BookingOwnershipTest`, `UpdateAppointmentCommandHandlerTest` |
| H3 | **Booking mass assignment.** The raw entity was bound, so a client could set `appointmentStatus` (skipping acceptance and payment), price fields (book for 1 cent), `dayOff` (blocking a provider's whole date) and `identifier` (collision). | The server stores only parties, times and service. Status, identifiers and day-off are server-authoritative, and the price comes only from the provider's catalogue. | `BookingOwnershipTest`, `BookingAppointmentCommandHandlerTest` |
| H4 | **Any account could read any customer's full record**, including phone, Stripe ids and card last4 (`GET /customers/{email}`). | The owner gets the full record. A related provider gets a `CustomerContact` projection. Anyone else gets 404, the same answer as an unknown address. | `CustomerProfileBoundaryTest` |
| H5 | **Customer table dump.** `GET /customers` was gated only on the Provider role, which anyone can self-register. | Scoped to the calling provider's subscribers and appointment counterparties, as projections, with no payment, consent or subscription data. | `CustomerProfileBoundaryTest`, `GetCustomersQueryHandlerTest` |
| H6 | **Customer profile squatting and forged relationships.** `POST /customers` had no owner check and persisted body fields as sent. A forged `subscribedProviderCollection` opened messaging to anyone. | Requires the caller's own email and the Customer role. The handler stores only an allowlist; subscriptions, appointments, payment and consent are reset. Provider create is allowlisted the same way. | `CustomerProfileBoundaryTest`, `ProviderProfileBoundaryTest` |
| H7 | **The login, register and QR rate limiters were one global bucket in the cloud.** Nothing processed `X-Forwarded-For`, so every request appeared to come from the Gateway, and one client sending about 11 requests a minute got every user 429s. HSTS never emitted, because `IsHttps` was false behind TLS-terminating ingress. | Forwarded-headers handling in ServiceDefaults, config-gated (ADR-033) and placed first in every pipeline, trusting private-range hops only. The Gateway overwrites (`Set`) client-supplied `X-Forwarded-*`. Enabled in the cloud graph for all 7 services and the Gateway. | `ForwardedHeadersTest`, `GatewayHardeningTest`, `AuthRateLimitTest.BehindAProxy_EachClientHasItsOwnAllowance`, `AppHostWiringTest` |

### Medium

| # | Finding | Remediation | Guarded by |
|---|---|---|---|
| M1 | **An anonymous `/logout` could write anything into the shared token denylist.** The access token was decoded, not validated, so a forged `jti` equal to the global cutoff id overwrote the incident kill switch, and random far-future rows grew a collection every request reads. | The token's signature, issuer and algorithm are validated, and it must belong to the account whose refresh token matched. The store refuses non-GUID `jti`s and clamps expiry. | `IdentityHardeningTest`, `TokenRevocationTest` |
| M2 | **Password reset and account deletion left other devices' access tokens valid** for up to 60 minutes. | A per-subject cutoff (`sub:<email>`), checked by every service's JWT middleware. | `IdentityHardeningTest`, `TokenRevocationTest.ASubjectCutoff*` |
| M3 | **No per-account limit on 6-digit email-code guesses.** | A code stops working after 5 wrong attempts; the 256-bit link still works. | `IdentityHardeningTest.EmailCode_*` |
| M4 | **Profile `PUT` replaced the whole document.** The caller could change their email, Stripe payout flags (bypassing the payment-ready gate), consent timestamps, `is_active` and embedded appointments. | Allowlisted fields only. Email and every server-owned field come from the stored record. | `CustomerProfileBoundaryTest`, `ProviderProfileBoundaryTest`, handler tests |
| M5 | **Booking role confusion.** A provider token could book as an arbitrary customer, and vice versa. | The caller must be the body's customer with the Customer role, or its provider with the Provider role. Provider-books-for-client is kept. | `BookingOwnershipTest` |
| M6 | **Cache-miss DoS.** `CacheAside` used one process-wide lock; on a 500 ms timeout it returned `default`, which routes turned into 404/204 for existing data. | 64 striped locks, and a lock timeout reads through to the factory. | `CacheAsideTest` |
| M7 | **Unbounded messaging.** Inbox and thread reads were `int.MaxValue`, and sends were unlimited. | Reads are clamped (`limit` 1–200). Sends are capped at 30 per minute per sender, always on. | `CustomerProfileBoundaryTest`, `MessageService` tests |
| M8 | **The calendar feed URL could take its host from the request `Host` header** (`AllowedHosts=*`). The feed URL is a bearer credential. | Request host only on a local run. Otherwise an https base is required, or 503 before any token is issued. The cloud now injects an https Gateway base, and the showcase QR base too. | `CalendarFeedTest`, `CalendarFeedBaseUrlTest`, `AppHostWiringTest` |
| M9 | **HSTS was never applied to the Gateway**, the only externally reachable app. | The Gateway receives the HSTS and forwarded-headers flags in the cloud graph. | `AppHostWiringTest` |
| M10 | **Third-party GitHub Actions were pinned by tag** in jobs holding `id-token: write`. | Every non-`actions/*` action is pinned to a commit SHA. | `PinnedThirdPartyActionsTest` |

### Low

| # | Finding | Remediation | Guarded by |
|---|---|---|---|
| L1 | Passwords over BCrypt's 72-byte limit were silently truncated. Email, password and device token had no size caps. | New passwords over 72 bytes are refused. Email is capped at 254 characters, device tokens at 4096, and oversized login input is refused after the same BCrypt cost. | `IdentityHardeningTest` |
| L2 | Password-reset requests were unlimited (email bombing). | They share the login rate-limit policy. | — |
| L3 | The reset link did not URL-escape a base64 token, so `+` broke. | Escaped. | `IdentityHardeningTest.ResetLink_*` |
| L4 | Existence oracle on Booking status, reschedule and payment routes (404 for unknown vs 403 for foreign). | A third party gets 404. | `BookingOwnershipTest` |
| L5 | Services and Profession catalogue writes had no role check and no list cap. | Provider role required, at most 50 entries per request. | `CatalogueWriteLimitsTest` |
| L6 | Script injection: `${{ inputs.* }}` inside `run:` (`ios-release.yml` on the signing runner, and 4 more workflows). | Moved to `env:`. | `WorkflowScriptInjectionTest` |
| L7 | The Gateway sent no security headers and echoed the request path in 404s. | `nosniff`, `no-referrer`, `DENY` and a `default-src 'none'` CSP on every response, including 5xx; `no-store` unless the destination set caching; the path is no longer echoed. | `GatewayHardeningTest`, `GatewayRoutingTest` |
| L8 | The Gateway relied on Kestrel's 30 MB default body limit. | 1 MB default, raised only on the media upload route. | `GatewayHardeningTest` |
| L9 | Non-JPEG uploads decoded at full size (a 40 MP PNG is about 160 MB RGBA). | PNG/WebP over 16 MP are refused from the header, before decoding. | `ImagePipeline` tests |
| L10 | The legacy Compose file published MongoDB (no auth) and Kafka on all interfaces. | Bound to `127.0.0.1`. | `DockerAndComposeHygieneTest` |

### Resolved in the same PR as follow-ups

| Finding | Remediation | Guarded by |
|---|---|---|
| **`/register` answered 409 for an existing address** (enumeration, and that path skipped BCrypt). | Always `202 pending_verification` at the same BCrypt cost. The existing owner gets an "already have an account" email and nothing is written. Password reset now also confirms the address, which is how an owner recovers one squatted by an unconfirmed registration. | `IdentityHardeningTest.Register_*`, `IdentityServiceTest` |
| **No refresh-token reuse detection.** | Rotation records the replaced hash. A rotated-out token presented again more than 30 s later ends the session and revokes every access token for the account. The client now serialises refreshes, so concurrent 401s no longer each spend the single-use token and sign the user out. | `IdentityHardeningTest.RefreshReplay_*`, `JwtDelegatingHandlerTests.ConcurrentRequests*` |
| **Stripe return URLs were built from `request.Host`.** | Built on `Payments:PublicBaseUrl` (the Gateway, https in the cloud); 503 when unset outside a local run. | `PaymentsAndStatusTest.PaymentSetup_WithoutAnHttpsPublicBase_*`, `AppHostWiringTest` |
| **Emails were stored in whatever case the client sent**, while `OwnershipGuard` compares case-insensitively, so a mixed-case row was invisible to its owner, could sit beside a duplicate, and was missed by erasure. | Normalised (trim + lower-case) at every entity setter, lookup filter and cache key (`AgendaBuddy.Library/Tools/Emails.cs`). Erasure matches any case via an escaped anchored regex and deletes every casing of a duplicate profile. Legacy rows need the operator backfill in `email-normalisation-backfill.md` before the unique indexes it describes can be created. | `EmailNormalisationTest` (unit and integration), `AccountErasureServiceTest` |
| **Aspire 13.5.3: GHSA-4g86-54fm-h9h8 (critical) and GHSA-f7vh-h5g3-7jrh (high).** | Bumped to 13.6.5. | `security-scan` dependency audit |

### Test-quality improvements

- **`AnonymousRouteSurfaceTest`.** No service sets a fallback authorization policy, so a route that forgets `RequireAuthorization()` ships public with nothing failing. This test reads every service's live endpoint table and fails on any anonymous route not declared in its allowlist.
- **Tests that pinned vulnerable behaviour were corrected.** Before this review, none of them sent a body whose emails differed from the stored record, which is how H1 and H2 survived. Specifically, `CustomerAuditTest.AC7` created a profile under an email its token did not own, and `ProviderPersistenceTest.AC6` relied on `PUT` overwriting server-owned lists.
- **The read-boundary tests assert on literal private values in the body,** not only on the status code. A route that answered 200 with the whole entity would otherwise pass.
- **Workflow structural guards** now cover every third-party action and every `run:` block, not just the two actions that were already listed.

## Still open

| Item | Why it is not fixed here |
|---|---|
| **A locked account answers faster than an unlocked one.** | This trade-off was deliberate (D-9): spending BCrypt on locked attempts amplifies DoS. With H7 fixed, the per-IP limiter bounds probing. |
| **The deploy identity holds Contributor + User Access Administrator at subscription scope** (`agenda-buddy-nys`). | Needs a human: restrict the `dev` GitHub Environment to `main`, and apply a no-privileged-roles condition as an Owner. CI applying it would lock the identity out. Steps: `docs/security/deploy-identity-hardening.md`. |
| **Booking `PUT` still writes the provider's embedded copy by whole-document replace** (ADR D-9, `agenda-buddy-2wf`). (`agenda-buddy-2wf`) | Needs a targeted positional `$set` in `ProviderService` that preserves status. |
| **Forwarded-header behaviour is unverified against live Azure Container Apps.** (`agenda-buddy-4cb`) | On the first cloud deploy, confirm that two clients get separate login allowances and that HSTS is emitted. |
