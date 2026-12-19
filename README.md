# WHOOP MCP Server

A self-hosted [Model Context Protocol](https://modelcontextprotocol.io) server for the
[WHOOP Developer API v2](https://developer.whoop.com/api), built with .NET 11 and the official
MCP C# SDK and packaged as a Docker image. It lets MCP clients such as Claude Code and Claude Desktop read your
recovery, sleep, strain/cycles, workouts, profile and body measurements.

## Features

- **16 tools** covering every v2 user endpoint, plus summaries:
  | Tool | WHOOP endpoint |
  |---|---|
  | `get_auth_status` | Local: connection status and login URL |
  | `get_profile` | `GET /v2/user/profile/basic` |
  | `get_body_measurements` | `GET /v2/user/measurement/body` |
  | `list_cycles`, `get_cycle` | `GET /v2/cycle`, `/v2/cycle/{id}` |
  | `get_cycle_sleep`, `get_cycle_recovery` | `GET /v2/cycle/{id}/sleep`, `/recovery` |
  | `list_recoveries` | `GET /v2/recovery` |
  | `list_sleeps`, `get_sleep` | `GET /v2/activity/sleep[/{uuid}]` |
  | `list_workouts`, `get_workout` | `GET /v2/activity/workout[/{uuid}]` |
  | `summarize_trends` | Pages all four collections; returns averages, min/max, recovery zones, trend and workouts by sport over 1–90 days |
  | `get_latest_snapshot` | Latest cycle, recovery and main sleep in one call |
  | `get_recent_webhook_events` | Local: recent verified webhook events |
  | `revoke_whoop_access` | `DELETE /v2/user/access` and deletes local tokens (needs `confirm=true`) |
- **Built-in OAuth 2.0 login** at `/auth/login`. Tokens are saved to a Docker volume and refreshed automatically.
  WHOOP rotates refresh tokens, so refreshes are single-flight and use a cross-process file lock.
  The new token is saved before it is used.
- **Two transports**: Streamable HTTP at `/mcp` (default) or stdio (`MCP_TRANSPORT=stdio`).
- **Webhook receiver** at `/webhooks/whoop`. It checks `X-WHOOP-Signature` (HMAC-SHA256), rejects
  timestamps more than 5 minutes off, and drops duplicates by `trace_id`.
- Retries once on 401 after a refresh. Honors `X-RateLimit-Reset` on 429.
- **Optional Redis cache** for older records, stored by day. See [Caching](#caching).
- Runs as non-root with a Docker healthcheck. Health data and tokens are never logged.

## 1. Create a WHOOP app

1. Sign in at the [WHOOP Developer Dashboard](https://developer-dashboard.whoop.com) and create an app.
2. Select scopes: `read:recovery`, `read:cycles`, `read:workout`, `read:sleep`, `read:profile`, `read:body_measurement`.
   The server also requests `offline`, which WHOOP needs before it issues a refresh token.
3. Add the redirect URL `http://localhost:8080/auth/callback`. If you set `WHOOP_REDIRECT_URI`, use that value instead.
4. Optional: set the webhook URL to `https://<your-public-host>/webhooks/whoop` with model version **v2**.
   WHOOP must be able to reach it over HTTPS, so use a tunnel or a reverse proxy.
5. Copy the client ID and secret.

## 2. Configure and run

```bash
cp .env.example .env        # fill in WHOOP_CLIENT_ID, WHOOP_CLIENT_SECRET, MCP_API_KEY
docker compose up -d --build
open http://localhost:8080/auth/login   # approve access in the browser, once
curl http://localhost:8080/auth/status  # {"connected":true,...}
```

Tokens are stored in the `whoop-data` volume at `/data/tokens.json`. You only need to log in again if
the grant is revoked or the refresh token expires.

## 3. Connect an MCP client

### Claude Code (HTTP)

```bash
claude mcp add --transport http whoop http://localhost:8080/mcp \
  --header "Authorization: Bearer $MCP_API_KEY"
```

### Claude Desktop or any stdio client

Log in once using the compose service above, which fills the `whoop-data` volume. Then point the client at a
stdio container that shares that volume:

```json
{
  "mcpServers": {
    "whoop": {
      "command": "docker",
      "args": [
        "run", "-i", "--rm",
        "-v", "whoop-data:/data",
        "-e", "MCP_TRANSPORT=stdio",
        "-e", "WHOOP_CLIENT_ID=your-client-id",
        "-e", "WHOOP_CLIENT_SECRET=your-client-secret",
        "whoop-mcp:latest"
      ]
    }
  }
}
```

The HTTP and stdio containers can run at the same time. A file lock stops them from refreshing the
rotating token at the same moment.

## Configuration

| Variable | Default | Description |
|---|---|---|
| `WHOOP_CLIENT_ID` / `WHOOP_CLIENT_SECRET` | — | OAuth app credentials. The secret also verifies webhooks. |
| `WHOOP_REDIRECT_URI` | `http://localhost:8080/auth/callback` | Must match the dashboard exactly |
| `PUBLIC_BASE_URL` | `http://localhost:8080` | Used to build the login link shown to users |
| `MCP_API_KEY` | (none) | If set, `/mcp` requires `Authorization: Bearer <key>` |
| `MCP_TRANSPORT` | `http` | `http` or `stdio` |
| `WHOOP_TOKEN_STORE_PATH` | `/data/tokens.json` | Token file location |
| `WHOOP_API_BASE_URL` | `https://api.prod.whoop.com/developer` | Override for testing |

## Caching

Off by default. Set `REDIS_CONNECTION` to a Redis you already run and older records are cached by UTC day:

- **Recent days** (today and the 2 before it) always come live from WHOOP and are then cached.
- **Older days** are read from the cache. If some are missing, the dates sent to WHOOP are narrowed to just those.
- If Redis is unreachable, tools call WHOOP directly.

This applies to the `list_*` tools and `summarize_trends`, for ranges up to a year. Everything else is always live.

| Variable | Default | Description |
|---|---|---|
| `REDIS_CONNECTION` | (none) | [StackExchange.Redis format](https://stackexchange.github.io/StackExchange.Redis/Configuration), e.g. `host:6379,password=secret,ssl=true`. Not a `redis://` URL. |
| `CACHE_LIVE_DAYS` | `2` | Days before today that are always live (0-30) |
| `CACHE_EXPIRY_DAYS` | `30` | How long cached days are kept (1-365) |

**Reaching Redis from the container.** `localhost` is the container itself. For Redis in another container, put both on the
same Docker network and use its container name. For Redis on the host, Docker Desktop provides `host.docker.internal`; on Linux,
add `--add-host=host.docker.internal:host-gateway`.

**Edits to older days.** Webhooks clear the affected type automatically. Without webhooks, such an edit can stay hidden until the
entry expires; ask for a `refresh`, an option on the cached tools. Cycles have no webhooks, so older ones always need this.

**Privacy.** Cached health data is stored unencrypted in Redis. Use a password, and TLS if it isn't on the same machine.
`revoke_whoop_access` and logging in again delete the previous login's cached data.

## Endpoints

| Path | Purpose |
|---|---|
| `POST /mcp` | MCP Streamable HTTP (HTTP transport only) |
| `GET /auth/login` → `/auth/callback` | OAuth authorization-code flow (8-character `state` in an HttpOnly cookie) |
| `GET /auth/status` | Connection status |
| `POST /webhooks/whoop` | WHOOP webhook receiver |
| `GET /healthz` | Health check |

## Development

No local SDK is needed; everything builds in Docker.

```bash
docker build --target test .      # run the xUnit v3 test suite
docker build -t whoop-mcp .       # build the runtime image
```

The Redis integration test is skipped unless `TEST_REDIS` (e.g. `localhost:6379`) is set. CI always runs it.

With a local .NET 11 SDK: `dotnet test --solution WhoopMcp.slnx`.

### CI and releases

- `.github/workflows/ci.yml` builds, runs the unit tests and smoke tests the image on every pull request and push to `master`.
- `.github/workflows/release.yml` runs when you push a version tag. It repeats CI, pushes an amd64/arm64 image to
  Docker Hub, then creates a GitHub release with `.tar.gz`/`.zip` builds (these need the ASP.NET Core 11 runtime) and checksums.

One-time setup: create a Docker Hub access token with read/write access. Then, under **Settings → Secrets and variables →
Actions**, add the variable `DOCKERHUB_USERNAME` and the secret `DOCKERHUB_TOKEN`.

```bash
git tag v1.0.0 && git push origin v1.0.0   # v1.1.0-beta.1 publishes a prerelease
```

### Layout

```
src/WhoopMcp.Server/
  Program.cs            host, transport switch, /mcp API-key filter, healthcheck mode
  Auth/                 token store (atomic file + lock), token manager, OAuth endpoints
  Api/                  typed WHOOP v2 client, models, pagination
  Caching/              optional Redis cache by day
  Tools/                MCP tool classes
  Insights/             pure trend aggregation
  Webhooks/             signature verification, event buffer, endpoint
tests/WhoopMcp.Tests/   unit tests (client, tokens, webhooks, insights)
```

## Security notes

- The compose file binds port 8080 to `127.0.0.1` only. Set `MCP_API_KEY` anyway. If you expose the
  server beyond localhost, put it behind TLS.
- `tokens.json` is created with mode `600` inside the volume.
- Webhook payloads only signal a change. Fetch the actual data with `get_sleep` or `get_workout`.

Not affiliated with or endorsed by WHOOP, Inc.
