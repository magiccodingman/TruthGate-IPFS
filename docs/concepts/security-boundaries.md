# Security boundaries

TruthGate reduces the need to expose Kubo directly, but it is not a claim of complete security.

## Publicly reachable

In the standard deployment:

- TruthGate HTTP/HTTPS;
- Kubo swarm TCP/UDP.

## Loopback-only inside the appliance

- Kubo RPC API on port `5001`;
- Kubo gateway on port `9010`.

## Authentication modes

### Browser session

Users sign in through the management portal. Host-only, Secure, HttpOnly session cookies protect interactive management behavior. Cookie-authenticated mutations require a same-origin browser request and an antiforgery token. Deleting an account or changing its password invalidates existing tickets; interactive circuits revalidate every 30 seconds. All current accounts are administrators.

### API key

API keys authorize node administration, including the Kubo RPC proxy. Per-domain scopes and user roles are not implemented. Keys are shown once and stored as hashes. A valid explicit key does not require a browser antiforgery token; an explicitly invalid key cannot fall back to an existing browser session.

### Anonymous metadata

Selected domain metadata is public by design. It should not expose secrets.

### Mapped site traffic

A public website is not expected to require an operator login merely to read published files. The domain-routing path uses the actual request host and is separate from the management portal. Host emulation through query parameters or development headers is not supported. Authentication, administrative RPC, and Blazor circuit paths are unavailable on mapped content hosts.

## Separate content origins

Executable content from arbitrary CIDs and IPNS names must not share the management browser origin. Configure an independent HTTPS gateway using `Gateway:ContentGatewayOrigin` (environment variable `Gateway__ContentGatewayOrigin`), for example `https://content.example.net`. It must use a different hostname and serve the standard `/ipfs/` and `/ipns/` paths. This setting does not start another gateway listener or make a mapped site into a raw gateway.

Authenticated requests for arbitrary raw content redirect to that origin. No management cookies, API-key query fields, or referrer are forwarded. Without a configured content origin these requests return `409`; mapped published sites keep working. `Gateway:ManagementHosts` optionally restricts management to exact hostnames. Secure cookie names changed, so existing operators must sign in again after upgrading.

## Native WebUI

The native IPFS WebUI is powerful because it can operate the node. TruthGate exposes it through authenticated routing instead of publishing the local Kubo interface.

## TLS

TruthGate terminates TLS. A self-signed certificate is used for IP addresses and unknown hosts; configured domains can receive ACME certificates.

TLS protects transport to TruthGate. It does not change the public nature of a CID shared on IPFS.

## Rate protection

Rate limiting, bans, whitelists, and TLS-churn detection reduce obvious abuse and expensive request patterns. They do not replace:

- host firewalling;
- updates;
- monitoring;
- resource limits;
- upstream DDoS protection;
- secure passwords;
- key rotation;
- backups.

## Forwarded headers

An upstream proxy can affect client IP, scheme, and host interpretation. Only trust forwarded headers from infrastructure you control. The standard deployment avoids this ambiguity by publishing TruthGate directly.
