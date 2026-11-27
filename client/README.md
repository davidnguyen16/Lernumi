# Lernumi frontend

The Next.js frontend uses the ASP.NET Core API in `../server/`. Authentication uses session cookies and CSRF protection. Browser requests go through Next.js rewrites; authenticated server components forward the session to the configured API.

## Run locally

Start Docker Desktop and the backend from the repository root:

Configure `server/.env` privately as described in the [backend setup](../server/README.md). Environment files and templates are excluded from version control.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\start-local.ps1
```

Use the startup script on a fresh clone to build the API image and seed the database. Rebuild the API image after changing backend source.

Then run these commands from `client/` with Node.js and pnpm installed:

```powershell
pnpm install --frozen-lockfile
pnpm dev
```

The frontend defaults to the local API at `http://localhost:8000` and frontend origin `http://localhost:3001`. These defaults work without an environment file. For custom settings, create `client/.env.local` privately; existing local settings are preserved.

Open **http://localhost:3001/auth**. Keep the frontend on `localhost`; the tool runtime uses the separate hostname `127.0.0.1:8000` to isolate cookies. The development server uses port 3001 to avoid another local application using port 3000.

Alternatively, run `scripts/start-local.ps1 -Client` from the root to start both parts. Ctrl+C stops the frontend; `docker compose -f server/compose.yaml down` from the root stops the backend while retaining the database and uploaded files.

Local demo users share the password `LernumiDemo123!`:

| Email | Access |
| --- | --- |
| `admin@lernumi.test` | Global administration and all institutions |
| `teacher@lernumi.test` | Teaching and marking within the seeded offering |
| `student@lernumi.test` | Learning, attempts, calendar, and personal workspaces |

Local verification and password-reset links appear in the API container logs.

## Connected features

The UI connects accounts and profiles; role/scope requests and approvals; institution, subject, term, offering, and assessment management; student attempts and group membership; marking and official results; personal workspaces and files; calendar events and plans; and administrator tool packages and versions.

The workspace text editor uses ETags to detect conflicting writes. Tool launch and replay use the `runtimeUrl` returned by the API. The included demo tool displays runtime context and capabilities.

API helpers live in `src/lib/api/`. Domain adapters live in `src/lib/admin/`, `src/lib/learning/`, and `src/lib/access-data.ts`. The backend remains responsible for authorization and validation. See the [integration guide](../docs/frontend-integration.md) and [API reference](../docs/api-reference.md).

## Checks

```sh
pnpm install --frozen-lockfile
pnpm typecheck
pnpm build
pnpm test:e2e
```

End-to-end tests require the Docker backend and seeded demo users to be running before `pnpm test:e2e`. Playwright starts or reuses the development frontend. On Windows the configuration uses installed Google Chrome. If Chrome is unavailable, use installed Microsoft Edge:

```powershell
$env:PLAYWRIGHT_CHANNEL = 'msedge'
pnpm test:e2e
Remove-Item Env:PLAYWRIGHT_CHANNEL
```

On other platforms, install Playwright's Chromium with `pnpm exec playwright install chromium`. Tests are restricted to local hostnames. Set `E2E_PASSWORD` if you changed the demo password. Avoid committing browser traces or environment files containing credentials.

Jenkins runs the API smoke test before the browser suite. Each CI job has its own PostgreSQL database and storage, with the API and browser runner in the same network namespace.

## Build and deployment configuration

Set `LERNUMI_API_URL` **before `pnpm build`**. Next.js records the rewrites from `next.config.ts` in its build output; changing the environment only when starting the server does not replace the compiled proxy destination. Supply the same backend URL when running SSR so server-side reads and browser proxy requests reach the same API. Build for the target environment when staging and production use different backend URLs, or provide an intentionally stable backend address across environments.

Set `FRONTEND_URL` to the public application origin in both Next.js and the API, for example `https://app.example.com`, and align the API's CORS and stateful domain settings. Browser `/api/*` and `/sanctum/*` requests remain on the application origin; tool runtime requests use the separate tool hostname. `LERNUMI_API_URL` is the backend address reachable by Next.js and may be an internal address; it is not the public frontend origin.

Keep `experimental.proxyClientMaxBodySize: '30mb'` in `next.config.ts` when building the frontend. Next.js otherwise buffers only the first 10 MiB of proxied request bodies, which can truncate uploads before the API receives them. The API accepts request bodies up to 32 MiB, with application limits of 20 MiB per document and 25 MiB per tool ZIP. Configure any outer production proxy to allow the full multipart body, such as the 32 MiB limit in the deployment guide, and verify uploads through the complete browser-to-API path.

The frontend and backend are connected locally. `Jenkinsfile` and `compose.ci.yaml` already run backend tests, type checks, a Next build, and browser E2E in local Docker. The selected deployment uses Vercel with Functions in Sydney for the frontend and Docker on an EC2 t4g.small ARM64 in Sydney for the backend. Frontend deployment and public API HTTPS are not complete; the backend production files currently prepare HTTP ACME verification and loopback diagnostics. The project owner writes CD: transfer a trusted source release through SSH, then build API and Nginx sequentially on EC2, migrate, and check health. A registry/ECR is optional. See the [deployment guide](../docs/ec2-jenkins-guide.md).

The historical t4g.nano guide is an optional smaller-instance reference. The selected EC2 is t4g.small with 1 GiB swap; Next.js runs on Vercel and Jenkins runs on the local machine.
