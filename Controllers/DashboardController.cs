using JobRunner.Api.Data;
using JobRunner.Api.Demo;
using JobRunner.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobRunner.Api.Controllers;

[ApiController]
[Route("dashboard")]
public class DashboardController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly DemoOptions _demo;
    private readonly DemoWorkerControl _control;

    public DashboardController(AppDbContext db, DemoOptions demo, DemoWorkerControl control)
    {
        _db = db;
        _demo = demo;
        _control = control;
    }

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
            demo = _demo.Enabled,
            serverTimeUtc = DateTimeOffset.UtcNow
        });
    }

    [HttpPost("jobs/{id:guid}/retry")]
    public async Task<IActionResult> Retry(Guid id)
    {
        // Retry is a write with no limit on it, so the public demo does not offer it.
        if (_demo.Enabled)
            return StatusCode(StatusCodes.Status403Forbidden,
                "Retry is disabled in the public demo. It is one more thing a stranger could press in a loop.");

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

        _control.Record("retry", $"someone retried {job.Id.ToString("N")[..8]} by hand");

        return Ok(job);
    }

    [HttpGet]
    [Produces("text/html")]
    public IActionResult Page() => Content(
        Html.Replace("__DEMO__", _demo.Enabled ? "true" : "false"), "text/html");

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
  button:disabled { opacity:.55; cursor:default; }
  .err { color:var(--dead); max-width:320px; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }

  /* demo panel */
  #demo { display:none; background:var(--panel); border:1px solid var(--line); border-radius:10px;
          padding:16px; margin-bottom:20px; }
  #demo .head { display:flex; align-items:baseline; gap:10px; flex-wrap:wrap; margin-bottom:12px; }
  #demo .head b { font-size:14px; }
  #demo .head span { color:var(--muted); font-size:12px; }
  .row { display:flex; align-items:center; gap:10px; flex-wrap:wrap; margin-bottom:14px; }
  .danger { background:#3a1618; border-color:#5b2024; color:#ffb4b4; }
  .danger:hover { background:#4a1b1f; }
  .msg { color:var(--muted); font-size:12px; flex:1; min-width:200px; }
  .workers { display:flex; gap:8px; flex-wrap:wrap; margin-bottom:14px; }
  .chip { border:1px solid var(--line); border-radius:99px; padding:3px 10px; font-size:12px; color:var(--muted); }
  .chip.running { border-color:#2b4c7e; color:#9dc0f0; }
  .chip.idle { border-color:#2b4c3a; color:#9ad8b0; }
  .chip.down { border-color:#5b2024; color:#ffb4b4; }
  .feed { font-family:ui-monospace,SFMono-Regular,Menlo,monospace; font-size:12px;
          border-top:1px solid var(--line); padding-top:10px; }
  .hide { display:none; }
  .ev { padding:2px 0; color:var(--muted); }
  .ev .t { color:#5c657a; margin-right:8px; }
  .ev .k { display:inline-block; min-width:62px; margin-right:8px; font-weight:600; }
  .k.killed { color:var(--dead); } .k.reclaim { color:var(--pending); } .k.claim { color:var(--running); }
  .k.ok { color:var(--ok); } .k.retry { color:var(--failed); } .k.dead { color:var(--dead); }
</style>
</head>
<body>
  <h1>JobRunner</h1>
  <div class="sub" id="sub">loading...</div>

  <div class="cards" id="cards"></div>

  <div id="demo">
    <div class="head">
      <b>Live demo</b>
      <span>Real queue, real workers, real PostgreSQL. Nothing on this page is animated for show.</span>
    </div>
    <div class="row">
      <button id="btnEnqueue">Enqueue a job</button>
      <button id="btnKill" class="danger">Kill a worker mid-job</button>
      <span class="msg" id="demoMsg"></span>
    </div>
    <div class="workers" id="workers"></div>
    <div class="feed" id="feed"></div>
  </div>

  <table>
    <thead>
      <tr><th>Type</th><th>Status</th><th>Attempts</th><th>Worker</th><th>Run at</th><th>Last error</th><th id="retryHead"></th></tr>
    </thead>
    <tbody id="rows"></tbody>
  </table>

<script>
const DEMO = __DEMO__;
const ORDER = ["Pending","Running","Succeeded","Failed","Dead"];
const LABEL = { Pending:"pending", Running:"running", Succeeded:"succeeded", Failed:"failed", Dead:"dead" };

function fmt(ts) {
  if (!ts) return "";
  return new Date(ts).toLocaleTimeString();
}

function msg(text) {
  const el = document.getElementById("demoMsg");
  if (el) el.textContent = text || "";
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
    const canRetry = !DEMO && (j.status === "Dead" || j.status === "Failed");
    return "<tr>" +
      "<td>" + j.type + "</td>" +
      '<td><span class="pill ' + j.status + '">' + j.status + "</span></td>" +
      "<td>" + j.attempts + "/" + j.maxAttempts + "</td>" +
      '<td class="mono">' + (j.lockedBy || "") + "</td>" +
      '<td class="mono">' + fmt(j.runAt) + "</td>" +
      '<td class="err" title="' + (j.lastError || "") + '">' + (j.lastError || "") + "</td>" +
      '<td' + (DEMO ? ' class="hide"' : '') + ">" + (canRetry ? '<button onclick="retry(\'' + j.id + '\')">retry</button>' : "") + "</td>" +
      "</tr>";
  }).join("");
}

async function retry(id) {
  const res = await fetch("/dashboard/jobs/" + id + "/retry", { method: "POST" });
  if (!res.ok) alert("Retry failed: " + res.status);
  load();
}

async function loadDemo() {
  if (!DEMO) return;

  const res = await fetch("/demo/state");
  if (!res.ok) return;
  const s = await res.json();

  document.getElementById("workers").innerHTML = s.workers.map(w => {
    const cls = w.state === "Running" ? "running" : w.state === "Idle" ? "idle" : "down";
    const job = w.jobType ? " · " + w.jobType : "";
    return '<span class="chip ' + cls + '">' + w.id + ' · ' + w.state + job + "</span>";
  }).join("") + '<span class="chip">lease ' + s.leaseTimeoutSeconds + "s</span>";

  document.getElementById("feed").innerHTML = s.events.map(e =>
    '<div class="ev"><span class="t">' + new Date(e.at).toLocaleTimeString() + "</span>" +
    '<span class="k ' + e.kind + '">' + e.kind + "</span>" + e.message + "</div>"
  ).join("");
}

async function enqueue() {
  const btn = document.getElementById("btnEnqueue");
  btn.disabled = true;
  try {
    const res = await fetch("/demo/jobs", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ seconds: 5 })
    });
    const body = await res.json();
    msg(res.ok ? body.message : (body.error || "Request failed (" + res.status + ")"));
  } finally {
    btn.disabled = false;
    load();
    loadDemo();
  }
}

async function killWorker() {
  const btn = document.getElementById("btnKill");
  btn.disabled = true;
  btn.textContent = "killing...";
  msg("looking for a worker that is holding a job...");
  try {
    const res = await fetch("/demo/kill", { method: "POST" });
    const body = await res.json();
    msg(res.ok ? body.message : (body.error || "Request failed (" + res.status + ")"));
  } finally {
    btn.disabled = false;
    btn.textContent = "Kill a worker mid-job";
    load();
    loadDemo();
  }
}

if (DEMO) {
  document.getElementById("demo").style.display = "block";
  document.getElementById("retryHead").classList.add("hide");
  document.getElementById("btnEnqueue").addEventListener("click", enqueue);
  document.getElementById("btnKill").addEventListener("click", killWorker);
  loadDemo();
  setInterval(loadDemo, 2000);
}

load();
setInterval(load, 3000);
</script>
</body>
</html>
""";
}
