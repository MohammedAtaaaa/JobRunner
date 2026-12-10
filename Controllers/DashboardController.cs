using JobRunner.Api.Data;
using JobRunner.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobRunner.Api.Controllers;

[ApiController]
[Route("dashboard")]
public class DashboardController : ControllerBase
{
    private readonly AppDbContext _db;

    public DashboardController(AppDbContext db) => _db = db;

    [HttpGet("stats")]
    public async Task<IActionResult> Stats()
    {
        var counts = await _db.Jobs
            .GroupBy(j => j.Status)
            .Select(g => new { status = g.Key, count = g.Count() })
            .ToListAsync();

        var recurringEnabled = await _db.RecurringJobs.CountAsync(r => r.Enabled);

        var oldestPending = await _db.Jobs
            .Where(j => j.Status == JobStatus.Pending)
            .OrderBy(j => j.RunAt)
            .Select(j => (DateTimeOffset?)j.RunAt)
            .FirstOrDefaultAsync();

        return Ok(new
        {
            counts,
            recurringEnabled,
            oldestPendingRunAt = oldestPending,
            serverTimeUtc = DateTimeOffset.UtcNow
        });
    }

    [HttpPost("jobs/{id:guid}/retry")]
    public async Task<IActionResult> Retry(Guid id)
    {
        var job = await _db.Jobs.FindAsync(id);

        if (job is null)
            return NotFound();

        if (job.Status != JobStatus.Dead && job.Status != JobStatus.Failed)
            return BadRequest("Only Dead or Failed jobs can be retried.");

        job.Status = JobStatus.Pending;
        job.Attempts = 0;
        job.RunAt = DateTimeOffset.UtcNow;
        job.LockedAt = null;
        job.LockedBy = null;
        job.LastError = null;

        await _db.SaveChangesAsync();

        return Ok(job);
    }

    [HttpGet]
    [Produces("text/html")]
    public IActionResult Page() => Content(Html, "text/html");

    private const string Html = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>JobRunner dashboard</title>
<style>
  :root { --bg:#0f1115; --panel:#171a21; --line:#262b35; --text:#e7eaf0; --muted:#8b93a7;
          --pending:#f5a623; --running:#3b82f6; --ok:#22c55e; --dead:#ef4444; --failed:#f97316; }
  * { box-sizing:border-box; }
  body { margin:0; background:var(--bg); color:var(--text);
         font:14px/1.45 -apple-system,Segoe UI,Roboto,sans-serif; padding:24px; }
  h1 { font-size:18px; margin:0 0 4px; }
  .sub { color:var(--muted); font-size:12px; margin-bottom:20px; }
  .cards { display:grid; grid-template-columns:repeat(auto-fit,minmax(130px,1fr)); gap:12px; margin-bottom:20px; }
  .card { background:var(--panel); border:1px solid var(--line); border-radius:10px; padding:14px; }
  .card .n { font-size:26px; font-weight:600; }
  .card .l { color:var(--muted); font-size:12px; text-transform:uppercase; letter-spacing:.06em; }
  .card.pending .n { color:var(--pending); } .card.running .n { color:var(--running); }
  .card.succeeded .n { color:var(--ok); } .card.dead .n { color:var(--dead); }
  .card.failed .n { color:var(--failed); }
  table { width:100%; border-collapse:collapse; background:var(--panel);
          border:1px solid var(--line); border-radius:10px; overflow:hidden; }
  th,td { text-align:left; padding:9px 12px; border-bottom:1px solid var(--line); font-size:13px; }
  th { color:var(--muted); font-weight:500; font-size:11px; text-transform:uppercase; letter-spacing:.06em; }
  tr:last-child td { border-bottom:none; }
  .pill { padding:2px 8px; border-radius:99px; font-size:11px; font-weight:600; }
  .pill.Pending { background:#3a2e12; color:var(--pending); }
  .pill.Running { background:#122a4a; color:var(--running); }
  .pill.Succeeded { background:#12351f; color:var(--ok); }
  .pill.Dead { background:#3a1618; color:var(--dead); }
  .pill.Failed { background:#3a2412; color:var(--failed); }
  .mono { font-family:ui-monospace,SFMono-Regular,Menlo,monospace; font-size:12px; color:var(--muted); }
  button { background:#22293a; color:var(--text); border:1px solid var(--line);
           border-radius:7px; padding:4px 10px; cursor:pointer; font-size:12px; }
  button:hover { background:#2c3548; }
  .err { color:var(--dead); max-width:320px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
</style>
</head>
<body>
  <h1>JobRunner</h1>
  <div class="sub" id="sub">loading...</div>

  <div class="cards" id="cards"></div>

  <table>
    <thead>
      <tr><th>Type</th><th>Status</th><th>Attempts</th><th>Run at</th><th>Last error</th><th></th></tr>
    </thead>
    <tbody id="rows"></tbody>
  </table>

<script>
const ORDER = ["Pending","Running","Succeeded","Failed","Dead"];
const LABEL = { Pending:"pending", Running:"running", Succeeded:"succeeded", Failed:"failed", Dead:"dead" };

function fmt(ts) {
  if (!ts) return "";
  return new Date(ts).toLocaleTimeString();
}

async function load() {
  const [stats, jobs] = await Promise.all([
    fetch("/dashboard/stats").then(r => r.json()),
    fetch("/jobs?take=25").then(r => r.json())
  ]);

  const byStatus = {};
  for (const c of stats.counts) byStatus[c.status] = c.count;

  document.getElementById("sub").textContent =
    "server time " + fmt(stats.serverTimeUtc) +
    "  ·  recurring enabled: " + stats.recurringEnabled +
    "  ·  oldest pending: " + (stats.oldestPendingRunAt ? fmt(stats.oldestPendingRunAt) : "none");

  document.getElementById("cards").innerHTML = ORDER.map(s =>
    '<div class="card ' + LABEL[s] + '"><div class="n">' + (byStatus[s] || 0) + '</div><div class="l">' + s + '</div></div>'
  ).join("");

  document.getElementById("rows").innerHTML = jobs.map(j => {
    const canRetry = j.status === "Dead" || j.status === "Failed";
    return "<tr>" +
      "<td>" + j.type + "</td>" +
      '<td><span class="pill ' + j.status + '">' + j.status + "</span></td>" +
      "<td>" + j.attempts + "/" + j.maxAttempts + "</td>" +
      '<td class="mono">' + fmt(j.runAt) + "</td>" +
      '<td class="err" title="' + (j.lastError || "") + '">' + (j.lastError || "") + "</td>" +
      "<td>" + (canRetry ? '<button onclick="retry(\'' + j.id + '\')">retry</button>' : "") + "</td>" +
      "</tr>";
  }).join("");
}

async function retry(id) {
  const res = await fetch("/dashboard/jobs/" + id + "/retry", { method: "POST" });
  if (!res.ok) alert("Retry failed: " + res.status);
  load();
}

load();
setInterval(load, 3000);
</script>
</body>
</html>
""";
}
