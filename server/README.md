# Lernumi ASP.NET Core API

The REST API uses C#, ASP.NET Core on .NET 10 LTS, EF Core and PostgreSQL 17. The Next.js frontend lives in `client/`. See the [API reference](../docs/api-reference.md) and [frontend integration guide](../docs/frontend-integration.md).

The API retains `/api/v1` for the application, `/api/tool/v1` for the isolated tool runtime, and `/sanctum/csrf-cookie` for browser clients. PostgreSQL and file storage keep their existing layout. Apply migrations to an existing database using the same database and migration history. Keep the existing `APP_KEY`, session cookie settings and tool token secret when moving an installation.

Each module maps its entities into `LernumiDbContext` for LINQ queries and writes. PostgreSQL-specific statements run on the same connection and transaction when a workflow needs explicit locks, atomic upserts or a specialized query. The `migrate` command applies the SQL files under `Persistence/Migrations/` using the existing `migrations` table.

## Run locally with Docker

Create `server/.env` privately. These settings match the default development ports.

```dotenv
APP_ENV=local
APP_URL=http://localhost:8000
FRONTEND_URL=http://localhost:3001
CORS_ALLOWED_ORIGINS=http://localhost:3001,http://localhost:3000
SANCTUM_STATEFUL_DOMAINS=localhost:3001,localhost:3000,localhost:8000
SESSION_SECURE_COOKIE=false
SESSION_DOMAIN=null
TOOL_RUNTIME_ORIGIN=http://127.0.0.1:8000
MAIL_MAILER=log
```

The Windows startup script creates `APP_KEY` when it is empty. For manual setup, generate the value once and add it to the file. Preserve the key on an existing installation.

```powershell
$lernumiKeyBytes = New-Object byte[] 32
$lernumiRandom = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$lernumiRandom.GetBytes($lernumiKeyBytes)
$lernumiRandom.Dispose()
'APP_KEY=base64:' + [Convert]::ToBase64String($lernumiKeyBytes)
```

From the repository root, start the API and database. Add `-Smoke` for the HTTP smoke test and `-Client` to start Next.js on port 3001. Add `-SkipBuild` to reuse the existing API image.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\start-local.ps1 -Smoke
```

The equivalent Compose commands are below.

```sh
docker compose -f server/compose.yaml build api
docker compose -f server/compose.yaml up -d --wait postgres
docker compose -f server/compose.yaml run --rm api migrate --seed
docker compose -f server/compose.yaml up -d --wait api
```

The API listens at `http://localhost:8000`. Use `/up` to check liveness and `/api/v1/health` to check PostgreSQL readiness. Tools use `http://127.0.0.1:8000` to keep platform cookies on the frontend hostname. Local PostgreSQL is available on `127.0.0.1:5433` with database/user `lernumi` and password `lernumi_dev`. The API container connects to `postgres:5432`. Database data lives in the `postgres_data` volume, and local uploads live under `server/storage/app`. Rebuild the API image after source changes.

## Run with the .NET SDK

Start PostgreSQL using Compose or set `DB_HOST`, `DB_PORT`, `DB_DATABASE`, `DB_USERNAME` and `DB_PASSWORD` for an existing local instance. Alternatively, supply `ConnectionStrings__Default` with an Npgsql connection string. Run from `server/` with the .NET 10 SDK installed.

```sh
dotnet run -- migrate --seed
dotnet run
```

The seeder creates permissions in each environment. When `APP_ENV` is `local` or `testing`, it also creates the demo administrator, teacher, student, offering, assessments and tool package. The demo email addresses are `admin@lernumi.test`, `teacher@lernumi.test` and `student@lernumi.test`. Their initial password defaults to `LernumiDemo123!`, and `DEMO_PASSWORD` overrides it before first seeding. Reseeding preserves existing passwords and tool version choices.

## Commands and checks

```sh
docker compose -f server/compose.yaml exec api dotnet Lernumi.Api.dll create-admin admin@example.com --name=Administrator
docker compose -f server/compose.yaml exec -T api dotnet Lernumi.Api.dll routes
docker compose -f server/compose.yaml exec -T api dotnet Lernumi.Api.dll smoke
```

The admin command reads the password from the terminal. The smoke test checks session cookies and CSRF, role permissions, seeded assessments, multipart uploads, ETag conflicts, and runtime tool isolation. The browser suite runs from `client/` with `pnpm test:e2e` and uses the `e2e-fixture` command to create and clean up its assessment. Jenkins runs the smoke test and browser suite against a dedicated `lernumi_testing` database.

## Backend modules

| Path | Responsibility |
| --- | --- |
| `Access/` | Registration, login, sessions, API tokens, profiles, roles, access requests, scope codes and audit |
| `Academic/` | Institutions, subjects, terms, teaching periods, offerings and assessments |
| `Learning/` | Assessment groups and attempts, marking, official results, calendar and plans |
| `Workspaces/` | Personal and assessment workspaces, folders, documents and storage |
| `Tools/` | Tool packages, immutable versions, isolated runtime, event batches and replay |
| `Media/` | Institution logos |
| `Persistence/` | Shared EF Core context, PostgreSQL migrations, demo seeding and browser test fixture |
| `Infrastructure/` | Database transactions, shared HTTP contracts, configuration and CLI |

Use the production Compose file with a private `server/.env.production`. The API runs behind Nginx and mounts the `app_storage` volume at `/app/storage/app`. Configure `MAIL_MAILER=smtp` and the mail host, credentials and sender for password recovery and verification. Local mail links appear in the API container logs. See the [EC2 and Jenkins guide](../docs/ec2-jenkins-guide.md) for deployment configuration.
