# JobRunner
[![CI](https://github.com/MohammedAtaaaa/JobRunner/actions/workflows/ci.yml/badge.svg)](https://github.com/MohammedAtaaaa/JobRunner/actions/workflows/ci.yml)

A background job system in .NET. You enqueue work, several workers claim it, and a job still finishes when the worker holding it dies in the middle. The interesting part is the failure path.

## Live demo

**https://jobrunner-demo.onrender.com**

A public dashboard on a real queue and a real PostgreSQL database, running the same worker code as this repo. Press **Enqueue a job** and it lands as `Pending`, gets claimed, and turns `Succeeded`. Press **Kill a worker mid-job** and the worker is cancelled while it holds a job: the row stays `Running` under that dead worker, with a lease nobody renews. When the lease expires, another worker's reclaim sweep puts the job back in the queue and claims it, so `Attempts` goes up and the `Worker` column changes hands.

The page refreshes every three seconds. The free instance sleeps after 15 minutes idle, so the first visit can take about a minute to wake up.

### What it looks like

A real run against PostgreSQL: a visitor queues a job, worker-3 claims it, worker-3 is killed while still holding the lease, and worker-2 reclaims it once the lease expires.

```
11:05:27 PM visitor a visitor enqueued demo.sleep 5s
11:05:27 PM claim   worker-3 claimed demo.sleep ec162d74 (attempt 1/3)
11:05:30 PM killed  worker-3 died while running demo.sleep ec162d74; lease left to expire
11:05:37 PM reclaim worker-2 reclaimed 1 job(s) whose lease had expired
11:05:37 PM claim   worker-2 claimed demo.sleep ec162d74 (attempt 2/3)
```

The dashboard during that run: before the kill, after the kill, and after the reclaim.

![dashboard before the kill](docs/screenshots/shot-1.jpg)

![dashboard after the kill, the row still Running under worker-3](docs/screenshots/shot-2.jpg)

![dashboard after the reclaim, worker-2 holds the job at attempt 2 of 3](docs/screenshots/shot-3.jpg)

## Stack

.NET 10, ASP.NET Core, EF Core, PostgreSQL, Docker.

## Quick start

Requires the .NET 10 SDK and Docker.

```bash
# 1. PostgreSQL 17 in a container
docker compose up -d

# 2. Point the app at the database and create the schema on startup
export ConnectionStrings__Default="Host=localhost;Port=5432;Database=jobrunner;Username=jobrunner;Password=jobrunner"
export JobRunner__AutoMigrate=true

# 3. Run
dotnet run
```

Open http://localhost:5238/dashboard.

`ConnectionStrings__Default` is the one setting you have to supply. Point it at an existing database instead of the compose one if you have one; `DATABASE_URL` also works, including the `postgres://` form a managed host hands you. On Windows PowerShell, set the same two names with `$env:ConnectionStrings__Default="..."`. If you would rather apply the schema yourself, run `dotnet ef database update` instead of setting `JobRunner__AutoMigrate`.
[12/13/26 10:17 PM] Instinct: ## How it works

### Claim

A worker takes one job at a time with a single statement: an `UPDATE` whose subquery picks the oldest due `Pending` row with `FOR UPDATE SKIP LOCKED`, and the same statement stamps the lease and increments `Attempts`.

```sql
UPDATE "Jobs"
SET "Status" = 'Running', "LockedAt" = now(), "LockedBy" = @worker, "Attempts" = "Attempts" + 1
WHERE "Id" = (
    SELECT "Id" FROM "Jobs"
    WHERE "Status" = 'Pending' AND "RunAt" <= now()
    ORDER BY "RunAt"
    FOR UPDATE SKIP LOCKED
    LIMIT 1
)
RETURNING *;
```

`SKIP LOCKED` is what lets several workers pull different rows at once instead of queueing behind the same one.

### Lease

A running job holds a lease: `LockedAt` plus the lease timeout, 30 seconds by default. While the job runs, a heartbeat refreshes `LockedAt` every `max(5, lease/3)` seconds, so a long job is not taken away from a worker that is still alive.

### Reclaim

Before each claim, every worker sweeps rows that are `Running` with a lease older than the timeout, and puts them back to `Pending`, or to `Dead` if they have no attempts left. A worker that dies leaves exactly the state that sweep looks for: `Running`, locked by an id that is gone, with a lease nothing renews. Recovery is the query that would have run anyway.

### Retry

A job that throws gets `LastError` set and is rescheduled with exponential backoff of `2^attempts` seconds, so 2s and then 4s with the default of three attempts. When the attempts run out, the job goes to `Dead`.

### Idempotency

Enqueueing with an idempotency key cannot create a second job. The guarantee is a partial unique index, `CREATE UNIQUE INDEX ... ON "Jobs" ("IdempotencyKey") WHERE "IdempotencyKey" IS NOT NULL`, and the API catches the unique violation and returns the job that won the race with `"replay": true`. A check-then-insert would not hold: two concurrent requests both see nothing and both insert. Recurring jobs reuse the key, built as name plus occurrence time (`every-minute:20261213220500`), so a restart or a second app instance cannot enqueue the same occurrence twice.

### Dead letter

A `Dead` job stays out of the queue and no worker will claim it again. `LastError` records why, and the dashboard can put it back to `Pending` with `Attempts` reset.

## Job states

| State | Meaning |
| --- | --- |
| `Pending` | Waiting for a worker. `RunAt` says when it becomes eligible, which is in the future for a retry. |
| `Running` | Claimed, holding a lease the heartbeat renews. |
| `Succeeded` | Finished without throwing. |
| `Dead` | Out of attempts, with `LastError` set. Not claimed again until it is retried by hand. |

## Endpoints

| Method | Route | Purpose |
| --- | --- | --- |
| `POST` | `/jobs` | Enqueue a job (`type`, `payload`, `runAt`, `idempotencyKey`) |
| `GET` | `/jobs?status=&take=` | List jobs, newest first |
| `GET` | `/jobs/{id}` | Get one job |
| `POST` | `/recurring` | Create a recurring job (`name`, `cron`, `type`, `payload`) |
| `GET` | `/recurring` | List recurring jobs |
| `GET` | `/dashboard` | Dashboard page |
| `GET` | `/dashboard/stats` | Counts per status, oldest pending, server time |
| `POST` | `/dashboard/jobs/{id}/retry` | Put a `Dead` job back to `Pending` |

Two job types are implemented: `demo.sleep` (payload is the number of seconds) and `demo.fail` (always throws, for watching the retry path).
[12/13/26 10:17 PM] Instinct: ## Demo mode

The public deployment runs with `JobRunner__Demo__Enabled=true`. That turns on three routes, `GET /demo/state`, `POST /demo/jobs` and `POST /demo/kill`, and locks every write a stranger could loop on: `POST /jobs`, `POST /recurring` and dashboard retry answer 403. With the flag unset, which is how the committed `appsettings.json` ships, the demo routes answer 404 and the dashboard has no demo panel.

The guardrails live in the app:

- 6 enqueues per 10 minutes per IP, and one kill per 20 seconds per IP.
- 20 enqueues a minute across all visitors.
- No enqueue while 25 jobs are already `Pending` or `Running`.
- `/demo/jobs` fixes the job type and clamps the duration to 2 to 10 seconds, so a visitor cannot choose a type or a payload.
- Finished jobs are deleted after an hour, and the table is capped at 400 rows.

The kill is not a simulation. It cancels the token the worker is running under and leaves the row exactly as a crashed process would: `Running`, locked by that worker, with a lease nobody renews. The reclaim sweep does the rest.

`Dockerfile` builds the image and `render.yaml` describes the deployed web service and its free PostgreSQL database.

## Configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `JobRunner:WorkerCount` | `3` | Workers in the process |
| `JobRunner:LeaseTimeoutSeconds` | `30` | Lease length; the heartbeat runs every `max(5, lease/3)` seconds |
| `JobRunner:AutoMigrate` | `false` | Apply EF migrations on startup |
| `JobRunner:Demo:Enabled` | `false` | Public demo routes and dashboard panel |

## What I would do next

- Typed handlers instead of the `switch` on `job.Type` that runs the two demo job types.
- A retry policy per job type, rather than one backoff rule for everything.
- Move the demo's rate limiting out of process memory, where it resets on restart and is not shared between instances.
- Metrics and tracing, so queue depth and attempt counts are time series instead of a page that polls.
