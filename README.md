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

## Configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `JobRunner:WorkerCount` | `3` | Concurrent workers in the process |
| `JobRunner:LeaseTimeoutSeconds` | `30` | How long a job lease lasts without a heartbeat |

## Stack

.NET 10 · ASP.NET Core · EF Core · Npgsql · PostgreSQL 17 · NCrontab · Docker Compose

## Roadmap

- Dashboard for queue depth, dead letter inspection and manual retry
- Per-job-type retry policies
- Distributed tracing
