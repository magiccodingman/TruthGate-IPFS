# First run

![TruthGate login](../../content/images/demo/login.webp)

## Generated administrator credentials

On the first boot, TruthGate creates:

```text
Username: admin
Password: a unique generated value
```

Retrieve it from the mode-0600 state file in a private operator terminal before rotating the account:

```bash
docker compose exec -T truthgate cat /data/truthgate/state/bootstrap-admin-password
```

The application persists the password hash before serving requests. The protected file survives a restart. After you change the password, the application removes the file.

For a standalone process or an existing configuration with no portal accounts, set `TRUTHGATE_BOOTSTRAP_ADMIN_PASSWORD` to a unique secret for one startup, then remove it from the process environment or Compose secret injection after the account is persisted. An existing configuration with other accounts retains them even if it has no account named `admin`. The historical shared bootstrap hash is removed at startup.

For recovery when every configured password is lost, stop the appliance, back up the protected config and remove the unusable accounts from the offline config. Supply the one-time bootstrap secret at the next start, sign in and rotate it. Keep the config and backup restricted throughout recovery.

## Open the portal

For an initial IP-only deployment:

```text
https://YOUR_SERVER_IP
```

The first connection uses a self-signed fallback certificate. Browser warnings are expected until a configured domain receives a trusted certificate.

## Required first actions

1. Sign in as `admin`.
2. Change the administrator password.
3. Create a second administrative account when appropriate.
4. Verify Kubo status.
5. Review storage settings.
6. Confirm external swarm reachability.
7. Back up the persistent paths.

## Native IPFS WebUI

Open the WebUI from the authenticated TruthGate navigation. It is proxied through TruthGate; do not expose Kubo's local WebUI or RPC listener directly.

## Verify Kubo

```bash
docker exec truthgate truthgate-kubo-status
```

From another node:

```bash
ipfs routing findpeer <TRUTHGATE_PEER_ID>
```

## Generated password override

Automated test environments may provide `TRUTHGATE_BOOTSTRAP_ADMIN_PASSWORD` directly to the container. Normal deployments should use the generated password rather than committing a shared credential to `.env`.
