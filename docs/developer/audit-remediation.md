# Audit remediation and review handoff

This branch implements the findings in the TruthGate-IPFS audit against `master` at `a4c5ab91740b8c9302022bcdca632219d5016778`. It also incorporates the connected-version pruning work from PR #19 with its original authorship, followed by acquisition/recovery fixes and regression tests.

## Changes to deployment and client behavior

### Keep content and administration on separate origins

Set `Gateway__ContentGatewayOrigin=https://content.example.net` if operators need arbitrary `/ipfs/<CID>/...` or `/ipns/<name>/...` browsing from the portal. That URL must be an independently hosted HTTPS gateway on a different hostname, with standard IPFS/IPNS path support. The option is a redirect destination, not a new listener. Without it these raw browsing routes return `409` with a configuration explanation. Mapped published websites keep serving their own content. The local Kubo node's identified WebUI CID remains available after login on the management host.

Optionally configure `Gateway:ManagementHosts` as an array of exact management hostnames (environment example: `Gateway__ManagementHosts__0=admin.example.net`). Exact configured DNS management hosts also become eligible for bounded ACME issuance without becoming content mappings. Mapped content hosts cannot access authentication, administrative RPC, or Blazor circuit routes. Development host simulation using `__host`, `X-Dev-Host`, and `DevEmulateHost` has been removed; use actual distinct local hostnames for development.

### Sign in again and protect cookie API requests

Session and antiforgery cookies now use Secure, host-only names. Existing sessions need a new login. Login/logout forms supply their own antiforgery tokens. Cookie-authenticated administrative API mutations, and every cookie-authenticated Kubo RPC request, require a matching browser origin plus the `X-TruthGate-CSRF` header. Fetch a token from `GET /auth/csrf` after login. Streaming APIs require the header so token validation cannot consume the upload body. The trusted WebUI receives the header automatically.

Explicit valid API keys continue to work without browser cookies or antiforgery. Prefer `X-API-Key`, `X-Admin-Key`, or `Authorization: Bearer`. Conflicting credentials fail authentication. A Kubo `key` operation argument is preserved when a cookie or explicit credential identifies the caller. All current users and keys are administrators; role and domain-scoped permissions are not implemented.

Changing a password or removing/recreating an account invalidates its old cookie. Interactive management circuits revalidate their session version every 30 seconds. Public metadata endpoints retain cross-origin GET/HEAD access without credentialed CORS.

### Persist and inspect publication jobs

Publication acceptance now means that the journal was written to persistent storage. By default journals live in `state/publications` beside the active configuration file. Keep this directory on the same persistent appliance volume as the configuration. An optional `Publishing__StorePath` overrides it. Do not point multiple independently running workers at the same journal directory. The journal flushes each file to disk before atomically renaming it. It does not synchronize the parent directory entry, so the process-crash evidence does not guarantee recovery after power loss or storage failure. The single running appliance owns the journal directory. Stop it before repairing a journal on disk.

Defaults:

| Setting | Default | Purpose |
| --- | --- | --- |
| `Publishing:MaxPendingJobs` | 32 | Bound nonterminal accepted work |
| `Publishing:MaxRetainedJobs` | 256 | Bound retained completed history |
| `Publishing:HistoryRetention` | 30 days | Expire completed history |
| `Publishing:AbandonedStagingAge` | 1 day | Clean unreferenced staging after a safe interval |

A successful upload returns `202 Accepted`, a `Location` header, and `{ jobId, staged, files, statusUrl }`. A queued upload is not yet a successful publication. The publish dialog displays durable state and offers refresh. Administrative routes:

```text
GET  /api/truthgate/v1/admin/{domain}/publish/{jobId}
GET  /api/truthgate/v1/admin/{domain}/publications
POST /api/truthgate/v1/admin/{domain}/publish/{jobId}/retry
```

States are `Queued`, `Running`, `Succeeded`, `Failed`, and `RecoveryRequired`. A retry is allowed only for `RecoveryRequired`; terminal failure requires a new upload. A restart requeues interrupted work from durable checkpoints. A failed MFS promotion restores the previous site/pointer when possible. Uncertain external IPNS publication or incomplete rollback remains recoverable and blocks subsequent work for that domain. Domain rename/delete is serialized with promotion and cannot silently invalidate an active or recovery job.

The CLI rejects nonzero `--batch-size` before uploading. Each accepted publication is a complete site replacement; independent batches were not safe. `--timeoutSeconds` is now honored and timeout/cancellation exits unsuccessfully.

### Upgrade dependencies and TLS

The .NET package references move from 10.0.10 to 10.0.15, with SQLitePCLRaw 2.1.13 to satisfy the matching EF Core dependency. Deploy with a current .NET 10 runtime/container as well as these package updates. TLS persistence stores leaf certificates with intermediates; Kestrel uses cached per-SNI certificate contexts. Legacy leaf-only PFX files can be reissued. Only exact configured hosts can trigger issuance, with bounded pending and active work.

## Finding-by-finding implementation

| ID | Finding | Implemented behavior and regression coverage |
| --- | --- | --- |
| TG-01 | Management/content origin sharing | Arbitrary raw content redirects to a separate configured HTTPS origin or returns 409. Mapped hosts cannot access management paths. Trusted local WebUI is explicit. Origin-boundary and raw browsing tests cover these decisions. |
| TG-02 | Reserved-prefix fallback auth gap | Catch-all content markers require endpoint authorization; lexical `/api`, `/auth`, and framework-prefix bypasses are removed. Anonymous reserved-looking marker requests are tested. |
| TG-03 | CSRF and credentialed CORS | Same-origin plus antiforgery checks protect cookie mutations; streaming APIs require a header. Only public metadata receives named read-only CORS. Login, cookie RPC, and explicit-key paths are tested. |
| TG-04 | Revocation and interactive authorization | Session version includes account identity, security stamp and password hash; cookie validation checks current configuration. Pages require authorization; open circuits revalidate. Account deletion/recreation and password-change regressions are covered. |
| TG-05 | Authentication after limiter decisions | Cookie and API-key validation run before both rate layers. One immutable key result is reused, including Kubo's operation-key collision. Production middleware-order tests exercise each key transport and cookie behavior. |
| TG-06 | Flush resets enforcement or loses increments | Live counters remain independent of persisted acknowledgements. Serialized transactional flushes acknowledge only committed deltas. Failure, concurrent-flush, minute/hour-window and admission tests use SQLite. |
| TG-07 | Policy hydration, expiry and IP identity | Startup hydrates policy and recent counters. Expired whitelists are removed, IP identity is canonicalized, purge comparisons use stored types, and old clean state is evicted. Restart, legacy rows and expiry are tested. |
| TG-08 | Incomplete watched IPNS versions | Pointer and target must be acquired, copied and pinned before current is committed or old complete versions are pruned. Identical pointers with incomplete local state are retried. Failed copy/pin and retention tests cover recovery. |
| TG-09 | Incorrect final site CID | Site identity/key files are included before the final CID is recorded, pinned, embedded in the pointer and returned for backup/status. Queue tests compare the final immutable content. |
| TG-10 | Missing TLS intermediate chain | Typed certificate bundles preserve issuers in PFX storage and Kestrel contexts. Root-only clients verify two distinct SNI chains over real loopback TLS, renewal and restart. |
| TG-11 | Unbounded broad-host issuance | Exact configured names and supported peer-host forms determine eligibility; pending/active issuance is bounded and removed hosts are pruned. Concurrent admissions and nested-name rejection are tested. |
| TG-12 | In-memory config changes despite failed save | Atomic, detached persistence commits before an immutable serialized snapshot is published. Failed writes, cancellation, concurrent writers and caller mutation isolation are tested. |
| TG-13 | JSON false treated as missing | Kubo shell configuration checks key presence instead of truthiness. Eight settings are checked for false/true/null/missing values and environment precedence. |
| TG-14 | Negative path cache becomes root | Missing paths are cached as explicit negative results; requested path and canonical directory cache keys preserve case. Repeated misses and case variants are tested. |
| TG-15 | Stale publication and mutable URL caches | Publication/IPNS mutations invalidate tracked MFS/CID/global entries. Mapped and IPNS responses revalidate rather than advertising immutable year-long caching; 304 keeps revalidation semantics. |
| TG-16 | Retry after outward response commitment | Gateway opens upstream headers, discards a stale response, invalidates state and retries once before copying outward status/body. HTTP integration verifies only the replacement body reaches the client. |
| TG-17 | Missing TGP host helper | Generated HTML defines and uses the host helper. Node executes the actual generated script for ordinary, configured IPNS-subdomain and Companion paths. |
| TG-18 | Unsupported IPNS asset markers | New rewrites keep JS/JSON assets under supported namespace paths. Both legacy tgcid and tgipns markers validate identifiers and require authorization; ambiguous markers are rejected. |
| TG-19 | Browser storage destruction | Rewritten HTML no longer unregisters workers or clears local/session/IndexedDB/cache storage. Regression checks generated output. |
| TG-20 | Unknown-length request bodies dropped | Body detection and non-owning streams forward chunked/unknown-length requests while omitting hop-by-hop framing. Integration verifies the received bytes and stripped credentials. |
| TG-21 | Volatile publish jobs and destructive promotion | Atomic journals, bounded admission/history, immutable checkpoints, rollback, restart replay, status/retry APIs and staging cleanup replace the unbounded volatile queue. Recovery/failure tests exercise each promotion boundary. |
| TG-22 | Partial-site CLI batches | Nonzero batching is rejected before network upload. Timeout applies to the operation. Loopback CLI checks cover both behaviors. |
| TG-23 | Domain rename breaks stored site path | Exact domain routing and metadata use the stored leaf, rename preserves legacy leaves, deletion respects configured root, and jobs block incompatible edits. Domain and path regressions cover this. |
| TG-24 | Full-file buffering and cancellation loss | Internal RPC passes original HttpContent directly with ResponseHeadersRead; public uploads stream non-owning bodies. Tokens flow through sends, payload reads, IPNS acquisition and staging. Streaming/cancellation tests cover transport. |

## Optimizations included

Key validation is performed once per request and checks the rotating internal key before expensive configured hashes. Configuration readers deserialize a detached immutable snapshot outside the writer lock instead of repeatedly serializing the live graph. TLS contexts are cached rather than rebuilt for every handshake. Publication uses one final site CID after content mutation. Rate history and publication admission/history are bounded. These are structural improvements; this branch does not claim production throughput or memory benchmarks.

## Independent loopback acceptance

The starting draft revision was `24cae7722d0d5d13aee79da58dc9a93ad3903df0`. The two follow-up fixes address real Kubo 0.42.0 behavior. TruthGate identifies the WebUI CID through Kubo's canonical `/webui/` endpoint. The management RPC proxy sends its own user agent after applying TruthGate's authentication and browser request checks.

- **Build and regression tests.** Release builds, both test suites (130 tests total), the Kubo settings Boolean matrix, and the production-mode publish passed locally.
- **Browser and gateway.** Chrome signed in and out, verified that rotating an account password redirected an already-open interactive Users page to login after 27 seconds, loaded Blazor assets, and listed files via cookie-authenticated Kubo RPC. Raw IPFS navigation redirected to a separate HTTPS origin that served the fixture. Kubo WebUI 4.12.0 loaded 22 JavaScript responses, connected to the isolated node, and completed normal RPC calls. A file-directory creation sent through the WebUI's injected browser adapter returned HTTP 200.
- **TLS.** A separate OpenSSL process trusted only the local fixture root and verified the app's persisted intermediate chain and management hostname after restart.
- **Interrupted publish.** A loopback relay held Kubo's successful IPNS response. TruthGate was killed with its journal at `Running`, `Prepared`, and `PublishAttempted`. The restarted app completed the same job on attempt two, with unchanged desired CIDs and completed staging cleanup. The old and new site roots remained recursively pinned, the mapped site served the recovered release, and a second isolated Kubo peer fetched its immutable index.
- **Bounded upload.** A 64 MiB browser multipart upload through the loopback relay returned HTTP 202 after 20.7 seconds and reached `Succeeded` about 1.5 seconds later. The sampled app RSS was 137 MiB at the start of browser automation and peaked at 238 MiB. This sample includes browser-management requests and publication work and represents one local fixture. A separate throttled request aborted after 16 chunks of 64 KiB and left publication history unchanged.

## Acceptance work for the next reviewer

The automated suites use real local TLS, SQLite and ASP.NET middleware, with a deterministic HTTP implementation of Kubo for failure injection. Independent loopback checks cover the cases recorded above. Complete the full acceptance matrix on this branch before merging or deploying:

1. Build and boot both production and development Docker images on AMD64 and ARM64. Recreate with persistent configuration, certificate, Kubo and publication-journal volumes.
2. Use separate management, mapped-site and raw-content gateway hosts. Verify login/logout, account revocation on an already open Blazor circuit, framework assets, Kubo WebUI file operations and CSRF headers in a real browser. Test the WebUI's actual module/network calls and CSP behavior.
3. Publish a representative large site and verify the final CID from another node, backup/export identity, metadata, generated TGP and domain assets. Exercise slow upload, client disconnect, range reads and cancellation while monitoring memory and temporary disk use.
4. Kill the process at each durable publication checkpoint, including after IPNS publication but before its response. Restart and verify idempotent replay, previous-version restoration, recovery status, stale staging cleanup and absence of data loss.
5. With real remote IPNS peers, simulate a target timeout, failed pin, missing local folder and repeated identical pointer. Confirm the previous complete version remains reachable until the replacement is ready.
6. Exercise ACME staging issuance/renewal for configured exact names and peer subdomains, inspect the served intermediate chain, remove a host during issuance, and confirm queue limits under load.
7. Measure rate-limit throughput and storage behavior at realistic IP cardinality. Write-behind counters can lose unflushed activity on abrupt process loss; the periodic flush is not a per-request durable log. Deployment should remain a single active process per SQLite database and publication journal.
8. Check all requested workflow results and inspect package vulnerability output in a clean runner. Local execution used a temporary MSBuild task registration override only because this sandbox blocks the WebAssembly task-host IPC; no override is committed or needed on ordinary runners.

The PR description records the exact completed build/test results and any environment-specific limits. No merge or deployment is part of this change.
