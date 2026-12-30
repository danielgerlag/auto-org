using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>API mode's dashboard of every org, and the live picture of one that it shows.</summary>
internal static class ControlPlaneUi
{
    public static void MapEndpoints(WebApplication app, ServerSecurityPolicy security, OrgMounts mounts)
    {
        app.MapPage(security, "/", () => Results.Redirect("/ui"));
        app.MapPage(security, "/ui", () => Results.Content(MultiOrgDashboardHtml, "text/html; charset=utf-8"));
        app.MapRead(security, "/api/orgs/{orgId}/topology", async ctx =>
        {
            var (org, refusal) = await mounts.FindAsync(ctx);
            if (org is null) return refusal!.ToResult();
            await org.RefreshAsync(ctx.RequestAborted);
            var bundle = org.Engine.ActiveBundle;
            return Results.Json(new
            {
                orgId = org.OrgId, org.Generation, org.Status,
                topology = OrgTopologyBuilder.BuildTopology(bundle.Spec, org.Config, null),
                bundle = OrgTopologyBuilder.BuildBundleEvidence(bundle),
                actorStates = org.Engine.GetAllActorStates(),
                pendingRoleTasks = org.RoleTasks.Interactive.GetPending(),
                flights = org.Engine.FlightLog.TakeLast(50)
            });
        });
    }

    private const string MultiOrgDashboardHtml = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <title>aorg-server · Multi-Org Control Plane</title>
          <style>
            body { font-family: ui-sans-serif, system-ui, sans-serif; background: #0b1020; color: #e2e8f0; margin: 0; padding: 24px; }
            h1 { margin: 0 0 8px; font-size: 22px; }
            .sub { color: #94a3b8; margin-bottom: 20px; font-size: 13px; }
            .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 16px; }
            .card { background: #131b31; border: 1px solid #24304f; border-radius: 10px; padding: 16px; }
            table { width: 100%; border-collapse: collapse; font-size: 13px; }
            th, td { text-align: left; padding: 8px; border-bottom: 1px solid #1e293b; }
            .badge { padding: 2px 8px; border-radius: 999px; font-size: 11px; background: #1e3a5f; color: #7dd3fc; }
            .paused { background: #4c1d24; color: #fca5a5; }
            button { background: #2563eb; color: #fff; border: 0; border-radius: 6px; padding: 5px 10px; cursor: pointer; font-size: 12px; margin-right: 4px; }
            button.sec { background: #334155; }
            pre { background: #090e1a; padding: 12px; border-radius: 8px; overflow: auto; max-height: 360px; font-size: 12px; }
          </style>
        </head>
        <body>
          <h1>aorg-server · Multi-Org Control Plane</h1>
          <div class="sub">Deployed organizations, live generation fencing, and cross-org role task inbox</div>
          <div class="grid">
            <div class="card">
              <h3>Deployed Organizations <button class="sec" onclick="refresh()">Refresh</button></h3>
              <table><thead><tr><th>Org ID</th><th>Name / Ver</th><th>Gen</th><th>Status</th><th>Actions</th></tr></thead><tbody id="orgs"></tbody></table>
            </div>
            <div class="card">
              <h3>Cross-Org Role Task Inbox</h3>
              <table><thead><tr><th>Org</th><th>Task / Role</th><th>Correlation</th><th>Respond</th></tr></thead><tbody id="role-tasks"></tbody></table>
            </div>
          </div>
          <div class="card" style="margin-top:16px">
            <h3 id="inspectTitle">Organization Inspector</h3>
            <pre id="inspect">Select an organization above to inspect topology, actor state, and flights.</pre>
          </div>
          <script>
            function tdText(text, bold) {
              const td = document.createElement('td');
              if (bold) { const b = document.createElement('b'); b.textContent = text; td.appendChild(b); }
              else td.textContent = text;
              return td;
            }
            function mkBtn(label, cls, fn) {
              const b = document.createElement('button');
              if (cls) b.className = cls;
              b.textContent = label;
              b.addEventListener('click', fn);
              return b;
            }
            async function refresh() {
              const oRes = await fetch('/v1/orgs'); const oData = await oRes.json();
              const orgsBody = document.getElementById('orgs');
              orgsBody.replaceChildren();
              const orgList = oData.orgs || [];
              if (orgList.length === 0) {
                const tr = document.createElement('tr');
                const td = document.createElement('td'); td.colSpan = 5;
                td.textContent = 'No organizations deployed yet. POST /v1/orgs/{orgId}/deploy';
                tr.appendChild(td); orgsBody.appendChild(tr);
              } else {
                for (const o of orgList) {
                  const tr = document.createElement('tr');
                  tr.appendChild(tdText(String(o.orgId), true));
                  tr.appendChild(tdText(`${o.orgName} v${o.orgVersion}`));
                  tr.appendChild(tdText(`#${o.generation}`));
                  const stTd = document.createElement('td');
                  const badge = document.createElement('span');
                  badge.className = 'badge' + (o.status === 'paused' ? ' paused' : '');
                  badge.textContent = String(o.status);
                  stTd.appendChild(badge); tr.appendChild(stTd);
                  const actTd = document.createElement('td');
                  actTd.appendChild(mkBtn('Inspect', 'sec', () => inspectOrg(o.orgId)));
                  actTd.appendChild(mkBtn(o.status === 'paused' ? 'Resume' : 'Pause', 'sec', () => toggle(o.orgId, o.status)));
                  tr.appendChild(actTd);
                  orgsBody.appendChild(tr);
                }
              }

              const aRes = await fetch('/v1/role-tasks/pending'); const aData = await aRes.json();
              const appBody = document.getElementById('role-tasks');
              appBody.replaceChildren();
              const pend = aData.pending || [];
              if (pend.length === 0) {
                const tr = document.createElement('tr');
                const td = document.createElement('td'); td.colSpan = 4;
                td.textContent = 'No pending role tasks.';
                tr.appendChild(td); appBody.appendChild(tr);
              } else {
                for (const p of pend) {
                  const tr = document.createElement('tr');
                  tr.appendChild(tdText(String(p.orgId)));
                  tr.appendChild(tdText(`${p.taskName || p.actorName} (${p.roleName})`));
                  tr.appendChild(tdText(String(p.correlationId)));
                  const decTd = document.createElement('td');
                  const fields = (p.schema && p.schema.responseFields) || [{ name: 'approved', type: 'Bool', optional: false }];
                  const req = fields.filter(f => !f.optional);
                  if (req.length === 1 && req[0].type === 'Bool') {
                    const bn = req[0].name;
                    decTd.appendChild(mkBtn('Approve', '', () => respond(p.orgId, p.taskId, { [bn]: true })));
                    decTd.appendChild(mkBtn('Reject', 'sec', () => respond(p.orgId, p.taskId, { [bn]: false })));
                  } else if (req.length === 1 && Array.isArray(req[0].options)) {
                    for (const opt of req[0].options.slice(0, 4))
                      decTd.appendChild(mkBtn(opt, 'sec', () => respond(p.orgId, p.taskId, { [req[0].name]: opt })));
                  } else {
                    decTd.appendChild(mkBtn('Open Inbox', 'sec', () => { location.href = '/ui/#inbox?org=' + encodeURIComponent(p.orgId); }));
                  }
                  tr.appendChild(decTd);
                  appBody.appendChild(tr);
                }
              }
            }
            async function inspectOrg(id) {
              document.getElementById('inspectTitle').textContent = 'Inspector: ' + id;
              const r = await fetch('/api/orgs/' + encodeURIComponent(id) + '/topology');
              document.getElementById('inspect').textContent = JSON.stringify(await r.json(), null, 2);
            }
            async function toggle(id, status) {
              await fetch('/v1/orgs/' + encodeURIComponent(id) + '/' + (status === 'paused' ? 'resume' : 'pause'), { method: 'POST' });
              refresh();
            }
            async function respond(orgId, taskId, response) {
              await fetch('/v1/orgs/' + encodeURIComponent(orgId) + '/role-tasks/' + encodeURIComponent(taskId) + '/respond', {
                method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify({ response })
              });
              refresh();
            }
            refresh(); setInterval(refresh, 4000);
          </script>
        </body>
        </html>
        """;
}
