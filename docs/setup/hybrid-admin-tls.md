# Opt-in hybrid TLS for an admin hostname

The pilot adds an HTTPS listener for a dedicated TruthGate management hostname. It prefers TLS 1.3 `X25519MLKEM768` and permits TLS 1.3 classical groups for clients without hybrid support. The stock Compose file, port 443, public browser compatibility and Kubo settings are unchanged. Existing certificates continue to authenticate the endpoints. The hybrid group protects key establishment on each connection where it is negotiated.

## Prepare the pilot

- Use a disposable appliance first. Choose an existing dedicated management DNS hostname that has no mapped content or raw-content gateway assignment. If using the management allowlist, include this hostname alongside existing entries. The pilot does not change the application's management allowlist.
- Set `TRUTHGATE_PILOT_HOST` to that DNS hostname and `TRUTHGATE_PILOT_CERT_DIR` to an absolute directory readable by the HAProxy container user (UID 99 in the pinned image). Provide `edge.pem` with the leaf, intermediates and matching private key. Provide `origin-ca.pem` containing the trust anchor(s) for the Kestrel certificate. Keep the private key restricted to the principals that need it. The two TLS endpoints can use independently issued certificates for the same hostname.
- Kestrel must serve a valid name-matching certificate and intermediates for that SNI. Keep Kestrel's existing ACME ownership and HTTP-01 route on port 80. Arrange separate issuance/renewal of the edge PEM with the operator's certificate manager. After replacing PEM files, recreate the proxy and retest both chains. A missing or invalid origin certificate fails the origin request instead of routing to HTTP.
- Test locally before binding outside loopback. The overlay publishes port 8443 on `127.0.0.1` by default. For an approved canary address set `TRUTHGATE_PILOT_BIND_IP` to that specific host address. Set `TRUTHGATE_PILOT_PORT` to change the host port if needed. Keep the stock port 443 outside this pilot. Clients using stock port 443 or a direct origin are outside the pilot even if they use the same hostname.

```sh
docker compose -f compose.yaml -f compose.hybrid-admin.yaml config
docker compose -f compose.yaml -f compose.hybrid-admin.yaml up -d
```

The HAProxy service shares the appliance network namespace and uses verified TLS to Kestrel at `127.0.0.1:443`. It checks the request Host and SNI against the configured pilot name, replaces proxy identity headers, and keeps the original Host and port for browser origin checks. Keep Kestrel's trusted forwarded-header boundary and avoid introducing unrelated listeners in that namespace. HAProxy terminates both connections and can read their contents. Same-appliance Kubo RPC and gateway traffic, public gateways, IPNS signatures, and volume encryption remain outside this pilot.

## Appliance restart

The pilot uses the same Docker `unless-stopped` policy as the appliance. Docker can restore a previously running pilot after an engine restart. An intentionally stopped pilot stays stopped. Compose waits for appliance health at initial start and restarts the dependent pilot during explicit Compose-managed dependency updates. Engine restarts use Docker's shared-network dependency ordering and do not rerun Compose's health gate. While Kestrel starts, the pilot can return 503. After engine maintenance, check both endpoints with verified TLS. If the shared namespace did not become available at engine startup, reapply the overlay once TruthGate is healthy.

[Docker restart policies](https://docs.docker.com/engine/containers/start-containers-automatically/) · [Compose dependency behavior](https://docs.docker.com/compose/how-tos/startup-order/)

## Verify and roll back

Run `bash docker/tests/hybrid-admin.sh` with Docker, Compose, OpenSSL and jq. It uses a disposable root CA and a Docker namespace without network interfaces other than loopback. The CI check verifies trusted origin readiness before testing name rejection, verifies recovery with the correct certificate, and forces a proxy process exit to check Docker auto-restart. It runs on AMD64 and ARM64. The official HAProxy image is pinned by multi-platform digest and uses OpenSSL 3.5. The .NET 10 Resolute image also ships OpenSSL 3.5 in the inspected AMD64 build. Library support and configured preference do not establish what a client negotiated.

For the actual pilot, use an OpenSSL 3.5+ client and supply the trust roots explicitly if using a fixture CA.

```sh
openssl s_client -connect "${TRUTHGATE_PILOT_HOST}:${TRUTHGATE_PILOT_PORT:-8443}" \
  -servername "$TRUTHGATE_PILOT_HOST" -verify_hostname "$TRUTHGATE_PILOT_HOST" \
  -verify_return_error -tls1_3 -groups X25519MLKEM768 -brief </dev/null
```

Require certificate verification and the named negotiated group. Repeat with `-groups X25519` for classical fallback and verify a TLS 1.2 client cannot use the pilot. Check HAProxy request logs for independent client and origin groups. These logs omit URLs, cookies and credentials. Record unknown/missing groups separately. Use fresh connections and test actual login, session revocation, Blazor WebSocket reconnect and CLI uploads using the pilot DNS name and port. Keep CLI certificate verification enabled. Validate ACME renewal, chain reload, supported browsers and unchanged public traffic before considering any broader activation.

To roll back, stop and remove `hybrid-admin` with the overlay and reapply the stock Compose file alone. Removing the published pilot port may recreate the appliance container, so use the normal maintenance procedure for a shared instance. Existing certificate ownership and persistent volumes stay with the stock appliance.

[Hybrid TLS groups (RFC 10024)](https://www.rfc-editor.org/rfc/rfc10024.html) · [OpenSSL group selection](https://docs.openssl.org/3.5/man3/SSL_CTX_set1_curves/)
