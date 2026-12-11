# JobRunner

A small, self-hosted background job system for .NET — a miniature Hangfire built on PostgreSQL. It queues work, runs it on multiple workers, retries failures with backoff, moves exhausted jobs to a dead letter state, recovers jobs from crashed workers, and supports recurring (cron) jobs and idempotent enqueueing.

Built to show how the hard parts actually work: leasing, concurrency, and exactly-once enqueueing.

## Features

- **Enqueue API** — schedule a job now or for a future time.
- **Multiple workers** — N concurrent workers claim jobs safely from the database.
- **Retry with exponential backoff** — 1s, 2s, 4s... up to `MaxAttempts`.
- **Dead letter** — jobs that exhaust their attempts stop being retried and are marked `Dead` with the last error.
- **Crash recovery** — a worker that dies mid-job has its job reclaimed by another worker once the lease expires.
- **Heartbeat** — a running job keeps renewing its lease, so long jobs are not stolen.
- **Recurring jobs** — cron-scheduled jobs, each occurrence enqueued exactly once.
- **Idempotent enqueue** — the same idempotency key never creates a second job.

## How it works

### Claiming work

Workers claim jobs with a single atomic statement, so two workers can never take the same row:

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

`SKIP LOCKED` lets each worker pick a different row instead of queueing behind the same one.

### Leases and recovery

Every running job holds a lease (`LockedAt`). A worker with a job longer than the lease keeps it alive with a heartbeat that refreshes `LockedAt` every few seconds. If a worker dies, the heartbeat stops, the lease expires, and another worker reclaims the job — moving it back to `Pending`, or to `Dead` if it has no attempts left.

### Idempotency

The guarantee does not come from a "check if it exists" query — two concurrent requests would both see nothing and both insert. It comes from a **partial unique index**:

```sql
CREATE UNIQUE INDEX ... ON "Jobs" ("IdempotencyKey") WHERE "IdempotencyKey" IS NOT NULL;
```

The API catches the unique violation and returns the job that won the race, with `"replay": true`.

### Recurring jobs

A scheduler service wakes every 5 seconds, finds `RecurringJob` rows whose `NextRunAt` has passed, enqueues one job per due occurrence, and advances `NextRunAt` using the cron expression (via NCrontab). Each occurrence gets the key `name:yyyyMMddHHmmss`, so a restart, a slow tick, or two app instances can never enqueue the same occurrence twice.

## Endpoints

| Method | Route | Purpose |
| --- | --- | --- |
| `POST` | `/jobs` | Enqueue a job (`type`, `payload`, `runAt`, `idempotencyKey`) |
| `GET` | `/jobs?status=&take=` | List jobs, newest first |
| `GET` | `/jobs/{id}` | Get one job |
| `POST` | `/recurring` | Create a recurring job (`name`, `cron`, `type`, `payload`) |
| `GET` | `/recurring` | List recurring jobs |

In demo mode `POST /jobs` and `POST /recurring` return 403. See [Live demo](#live-demo).

Job statuses: `Pending`, `Running`, `Succeeded`, `Failed`, `Dead`.

Demo job types: `demo.sleep` (payload = seconds), `demo.fail` (always throws, for testing retries).

## Getting started

Requires the .NET 10 SDK and Docker.

```bash
# 1. Start PostgreSQL
docker compose up -d

# 2. Restore packages and apply migrations
dotnet restore
dotnet ef database update

# 3. Run
dotnet run
```

The API listens on the port printed at startup (see `Properties/launchSettings.json`).

Connection string lives in `appsettings.Development.json` (not committed). Copy the shape into your own file:

```json
{
  "ConnectionStrings": {
    "Default": "Host=localhost;Port=5432;Database=jobrunner;Username=jobrunner;Password=yourpassword"
  }
}
```

## Try it

```bash
# Enqueue a job that takes 5 seconds
curl -X POST http://localhost:5238/jobs -H "Content-Type: application/json" \
  -d '{"type":"demo.sleep","payload":"5"}'

# Enqueue idempotently — run it twice, you get the same job back
curl -X POST http://localhost:5238/jobs -H "Content-Type: application/json" \
  -d '{"type":"demo.sleep","payload":"2","idempotencyKey":"order-123"}'

# A recurring job every minute
curl -X POST http://localhost:5238/recurring -H "Content-Type: application/json" \
  -d '{"name":"every-minute","cron":"*/1 * * * *","type":"demo.sleep","payload":"1"}'

# A job that always fails, to watch backoff then Dead
curl -X POST http://localhost:5238/jobs -H "Content-Type: application/json" \
  -d '{"type":"demo.fail","payload":""}'
```

## Live demo

A public copy of this runs on Render (see [APPLY.md](APPLY.md) if the link is not up yet). It is the same
app, the same schema and the same worker code, plus one route group that stays off unless
`JobRunner__Demo__Enabled=true`.

What a visitor gets:

- **The queue, live.** Counts per status, the newest 25 jobs, and which worker is holding each running job.
  The page refreshes every three seconds.
- **One button that queues a job.** `demo.sleep` for five seconds: it lands as `Pending`, gets claimed,
  turns `Succeeded`.
- **One button that kills a worker.** The worker dies while it is holding a job, and the job comes back on
  its own.

### The kill button is not a simulation

It aborts the task that worker is running, then leaves the row alone: still `Running`, still locked by the
dead worker, with a lease nobody renews. That is exactly the state a crashed process leaves behind. Nothing
in the demo rewrites a status to make the page look right.

What follows is the normal recovery path this README already describes: another worker's reclaim query finds
`Status = 'Running' AND LockedAt < now() - lease`, puts the job back to `Pending`, and claims it again. Watch
`Attempts` go from `1/3` to `2/3` and the `Worker` column change hands. The event feed on the page shows the
kill, the reclaim, the new claim and the finish, in order, with timestamps.

### What it looks like

A real run against PostgreSQL: a visitor queues a job, worker-3 claims it, worker-3 is killed while still holding the lease, and worker-2 reclaims it once the lease expires.

```
11:05:27 PM visitor a visitor enqueued demo.sleep 5s
11:05:27 PM claim   worker-3 claimed demo.sleep ec162d74 (attempt 1/3)
11:05:30 PM killed  worker-3 died while running demo.sleep ec162d74; lease left to expire
11:05:37 PM reclaim worker-2 reclaimed 1 job(s) whose lease had expired
11:05:37 PM claim   worker-2 claimed demo.sleep ec162d74 (attempt 2/3)
```

The dashboard during that run, in order: fresh, killed, reclaimed.

The dashboard during that run, in order: fresh, killed, reclaimed.

![demo](docs/screenshots/shot-1.jpg)

![demo](docs/screenshots/shot-2.jpg)

![demo](docs/screenshots/shot-3.jpg)

### Guardrails

- **Off by default.** Without `JobRunner__Demo__Enabled=true` the `/demo/*` routes answer 404, the dashboard
  has no demo panel, and the seeder never runs. The committed `appsettings.json` leaves it off.
- **`POST /jobs`, `POST /recurring` and dashboard retry are locked while the demo is on.** The only way into
  the queue is `POST /demo/jobs`, which fixes the job type and clamps the duration to 2-10 seconds. A visitor
  cannot enqueue an arbitrary type, a payload, or a recurring job.
- **Per-visitor caps.** 6 jobs per 10 minutes per IP, and one kill per 20 seconds. Enforced in memory.
- **Queue-depth and global caps.** No enqueue while 25 jobs are already pending or running, and at most 20
  demo enqueues a minute across all visitors.
- **Seeded history is marked.** On first start the app seeds six finished jobs so the page is never empty.
  Those rows carry an `IdempotencyKey` of `seed:...`, so the API shows them as seeded.
- **The database stays small.** Finished jobs are deleted after an hour and the table is capped at 400 rows.
  A small job is queued every 45 seconds when the queue goes quiet, so the page always has movement.

### Run it locally

```bash
docker compose up -d

export ConnectionStrings__Default="Host=localhost;Port=5432;Database=jobrunner;Username=jobrunner;Password=jobrunner"
export JobRunner__AutoMigrate=true
export JobRunner__Demo__Enabled=true
export JobRunner__LeaseTimeoutSeconds=10

dotnet run
```

Then open http://localhost:5238/dashboard.

### Demo configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `JobRunner:Demo:Enabled` | `false` | Turns the demo routes and panel on |
| `JobRunner:Demo:EnqueuePerVisitor` | `6` | Jobs one IP may queue |
| `JobRunner:Demo:EnqueueWindowMinutes` | `10` | Window for the per-visitor cap |
| `JobRunner:Demo:MaxQueueDepth` | `25` | Pending + Running ceiling |
| `JobRunner:Demo:MaxJobsPerMinute` | `20` | Global enqueue cap |
| `JobRunner:Demo:KillCooldownSeconds` | `20` | Per-visitor kill cooldown |
| `JobRunner:Demo:KillJobSeconds` | `12` | Length of the job the kill button queues |
| `JobRunner:Demo:WorkerRestartSeconds` | `15` | How long a killed worker stays down |
| `JobRunner:Demo:SeedJobs` | `7` | Seed only if the table is emptier than this |
| `JobRunner:Demo:KeepAliveSeconds` | `45` | Quiet-queue top-up interval |
| `JobRunner:Demo:RetentionMinutes` | `60` | Finished jobs are deleted after this |
| `JobRunner:Demo:MaxStoredJobs` | `400` | Hard cap on rows |

### Demo endpoints

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/demo/state` | Workers, the job each is holding, the event feed, the lease length |
| `POST` | `/demo/jobs` | Queue one `demo.sleep` job (2-10s) |
| `POST` | `/demo/kill` | Kill a worker that is holding a job |

All three answer 404 unless the demo is enabled.

## Deploying the demo

`Dockerfile` builds the app, `render.yaml` describes the web service and a free PostgreSQL for it, and the
app migrates on startup when `JobRunner__AutoMigrate=true`. The step-by-step is in
[APPLY.md](APPLY.md).

## Configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `JobRunner:WorkerCount` | `3` | Concurrent workers in the process |
| `JobRunner:LeaseTimeoutSeconds` | `30` | How long a job lease lasts without a heartbeat |
| `JobRunner:AutoMigrate` | `false` | Apply EF migrations on startup (for hosts with no pre-deploy hook) |
| `JobRunner:Demo:Enabled` | `false` | Turns the public demo on. See Live demo above. |

## Stack

.NET 10 · ASP.NET Core · EF Core · Npgsql · PostgreSQL 17 · NCrontab · Docker Compose

## Roadmap

- Dashboard for queue depth, dead letter inspection and manual retry
- Per-job-type retry policies
- Distributed tracing

