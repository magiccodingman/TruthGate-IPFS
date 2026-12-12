# API authentication

## API keys

Create keys from the authenticated API settings page.

![Creating an API key](../../content/images/demo/api-add-dark.webp)

Every current key grants node administration access; per-domain key scopes are not implemented. A key is displayed only when created. Store it in a password manager or secret store.

TruthGate stores a hash rather than a recoverable copy. Losing the original value requires creating a new key.

## Header

Preferred:

```http
X-API-Key: YOUR_KEY
```

## Query string

Legacy or convenience forms may be accepted on supported routes:

```text
?api_key=YOUR_KEY
?key=YOUR_KEY
```

`X-Admin-Key` and `Authorization: Bearer YOUR_KEY` are also accepted. Conflicting credential transports are rejected. On Kubo RPC requests with a session or an explicit credential, `key` remains a Kubo operation argument (for example the key selected by `name/publish`). Only a bare legacy `?key=` is treated as the credential.

Headers are preferred because URLs are more likely to appear in browser history, proxy logs, analytics, screenshots, and copied links.

## Session authentication

Browser-based management uses a Secure, HttpOnly, host-only session cookie. Login and logout forms include an antiforgery token. For cookie-authenticated administrative mutations, fetch `GET /auth/csrf` on the management origin and send the returned token in `X-TruthGate-CSRF`, together with the session cookie. Requests must have a matching browser origin. Every cookie-authenticated Kubo RPC request requires this check, including GET, because Kubo operations can mutate state.

The native WebUI receives this token through the authenticated HTML rewrite. API clients should use an explicit API-key header. Public metadata GET/HEAD endpoints permit cross-origin reads without credentials; management and Kubo routes do not enable cross-origin credentialed access.

## Responses

Invalid, missing, and suspended credentials should not reveal which condition occurred. Credentials are resolved before rate-protection admission. A ban may still deny access according to its policy; an IP whitelist never supplies authentication.

## Rotation

1. Create a replacement key.
2. Update the client.
3. Verify successful requests.
4. Revoke the old key.

Never commit API keys to source control or `.env.example`.
