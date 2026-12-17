using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AjdinOptimizer.Model;
using AjdinOptimizer.Util;

namespace AjdinOptimizer.Report
{
    public static class ReportWriter
    {
        public static void WriteJson(RunReport r, string path)
        {
            var opts = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
            File.WriteAllText(path, JsonSerializer.Serialize(r, opts));
        }

        private static string H(string s) => WebUtility.HtmlEncode(s ?? "");

        private static string Pct(long before, long after)
        {
            if (before <= 0 || before == after) return "";
            double p = 100.0 * (before - after) / before;
            return (p >= 0 ? "-" : "+") + Math.Abs(p).ToString("0.0") + "%";
        }

        public static void WriteHtml(RunReport r, string path)
        {
            var sb = new StringBuilder();
            sb.Append(@"<!DOCTYPE html><html lang=""bs""><head><meta charset=""utf-8""><title>Ajdin GTA Optimizer - izvještaj</title>
<meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<style>
:root{--bg:#0f1115;--panel:#171a21;--line:#262b36;--txt:#e6e8ee;--mut:#8b93a7;--acc:#ff6a3d;--ok:#3ecf8e;--warn:#f5b942;--crit:#ff4d5e}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--txt);font:14px/1.45 Segoe UI,Roboto,Arial,sans-serif}
header{padding:28px 32px;border-bottom:1px solid var(--line)}h1{margin:0;font-size:22px;letter-spacing:.5px}h1 span{color:var(--acc)}
.sub{color:var(--mut);margin-top:6px}main{padding:24px 32px;max-width:1400px}
.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(210px,1fr));gap:14px;margin-bottom:22px}
.card{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:16px}.card .k{color:var(--mut);font-size:12px;text-transform:uppercase;letter-spacing:.6px}
.card .v{font-size:22px;font-weight:600;margin-top:6px}.card .d{color:var(--ok);font-size:13px;margin-top:2px}
h2{font-size:16px;margin:28px 0 10px}table{width:100%;border-collapse:collapse;background:var(--panel);border:1px solid var(--line);border-radius:10px;overflow:hidden}
th,td{padding:8px 10px;border-bottom:1px solid var(--line);text-align:left;vertical-align:top}th{color:var(--mut);font-weight:600;font-size:12px;text-transform:uppercase}
tr:last-child td{border-bottom:0}.num{text-align:right;white-space:nowrap}.tag{display:inline-block;padding:1px 7px;border-radius:20px;font-size:11px;font-weight:600}
.Info{background:#24304a;color:#9fb8ff}.Warning{background:#3d3218;color:var(--warn)}.Critical{background:#3d1820;color:var(--crit)}
.small{color:var(--mut);font-size:12px}details{margin:2px 0}summary{cursor:pointer;color:var(--mut)}code{color:#ffb38f}
</style></head><body>");
            sb.Append($"<header><h1>AJDIN <span>GTA OPTIMIZER</span></h1><div class=\"sub\">{H(r.InputPath)} &nbsp;•&nbsp; preset {H(r.Preset)} &nbsp;•&nbsp; {(r.AnalyzeOnly ? "samo analiza" : "optimizacija")} &nbsp;•&nbsp; {r.Started:dd.MM.yyyy HH:mm}</div></header><main>");

            sb.Append("<div class=\"cards\">");
            Card(sb, "Fizička memorija (GPU)", Rsc7.Format(r.PhysicalBefore) + " → " + Rsc7.Format(r.PhysicalAfter), Pct(r.PhysicalBefore, r.PhysicalAfter));
            Card(sb, "Virtualna memorija", Rsc7.Format(r.VirtualBefore) + " → " + Rsc7.Format(r.VirtualAfter), Pct(r.VirtualBefore, r.VirtualAfter));
            Card(sb, "Veličina na disku", Rsc7.Format(r.DiskBefore) + " → " + Rsc7.Format(r.DiskAfter), Pct(r.DiskBefore, r.DiskAfter));
            Card(sb, "Fajlovi", $"{r.FilesChanged} / {r.FilesScanned}", r.FilesFailed > 0 ? r.FilesFailed + " grešaka" : "promijenjeno");
            Card(sb, "Problemi", $"{r.CountIssues(IssueSeverity.Critical)} kritično · {r.CountIssues(IssueSeverity.Warning)} upozorenja", "");
            if (r.ClothingModelsChecked > 0) Card(sb, "Odjeća provjerena", $"{r.ClothingModelsChecked} modela", $"noge analizirane: {r.LegsAnalyzed}");
            sb.Append("</div>");
            if (!string.IsNullOrEmpty(r.HeatMapPath) && File.Exists(r.HeatMapPath))
                sb.Append($"<p><a style=\"color:#ff6a3d\" href=\"{H(Path.GetFileName(r.HeatMapPath))}\">🗺 Otvori mapu opterećenja servera</a></p>");

            // biggest assets
            sb.Append("<h2>Najteži asseti (prije)</h2><table><tr><th>Fajl</th><th>Tip</th><th class=num>Fizička</th><th class=num>Virtualna</th><th class=num>Poslije</th><th class=num>Trokuta (High)</th><th>LOD</th></tr>");
            foreach (var f in r.Files.Where(f => f.Before != null && f.Before.IsResource).OrderByDescending(f => f.Before.PhysicalBytes + f.Before.VirtualBytes).Take(40))
            {
                var a = f.After ?? f.Before;
                sb.Append($"<tr><td>{H(f.RelativePath)}</td><td>{f.Category}</td><td class=num>{Rsc7.Format(f.Before.PhysicalBytes)}</td><td class=num>{Rsc7.Format(f.Before.VirtualBytes)}</td>" +
                          $"<td class=num>{(f.Changed ? Rsc7.Format(a.PhysicalBytes + a.VirtualBytes) + " <span class=small>" + Pct(f.Before.PhysicalBytes + f.Before.VirtualBytes, a.PhysicalBytes + a.VirtualBytes) + "</span>" : "<span class=small>bez promjene</span>")}</td>" +
                          $"<td class=num>{(f.TrianglesHigh > 0 ? f.TrianglesHigh.ToString("N0") : "")}</td><td>{H(f.LodLevels)}</td></tr>");
            }
            sb.Append("</table>");

            // issues
            var issues = r.AllIssues.Where(i => i.Severity != IssueSeverity.Info || (i.Code != "YMAP_STATS")).OrderByDescending(i => i.Severity).ThenBy(i => i.File).ToList();
            sb.Append($"<h2>Problemi i preporuke ({issues.Count})</h2><table><tr><th>Nivo</th><th>Fajl</th><th>Opis</th></tr>");
            foreach (var i in issues.Take(3000))
            {
                string img = "";
                if (!string.IsNullOrEmpty(i.ImagePath) && File.Exists(i.ImagePath))
                {
                    var relImg = Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(path)), i.ImagePath).Replace('\\', '/');
                    img = $"<div><a href=\"{H(relImg)}\"><img src=\"{H(relImg)}\" style=\"max-width:280px;margin-top:6px;border:1px solid #262b36;border-radius:6px\"></a></div>";
                }
                sb.Append($"<tr><td><span class=\"tag {i.Severity}\">{i.Severity}</span></td><td>{H(i.File)}{(i.Line > 0 ? ":" + i.Line : "")}</td><td>{H(i.Message)} <span class=small>{H(i.Code)}</span>{img}</td></tr>");
            }
            sb.Append("</table>");

            // changes
            var changed = r.Files.Where(f => f.Changed).ToList();
            sb.Append($"<h2>Promjene po fajlu ({changed.Count})</h2><table><tr><th>Fajl</th><th>Šta je urađeno</th></tr>");
            foreach (var f in changed)
            {
                sb.Append($"<tr><td>{H(f.RelativePath)}<div class=small>{f.Seconds:0.0}s</div></td><td>");
                foreach (var a in f.Actions) sb.Append($"<div>{H(a)}</div>");
                if (f.Textures.Count > 0)
                {
                    long b = f.Textures.Sum(t => t.BytesBefore), a2 = f.Textures.Sum(t => t.BytesAfter);
                    sb.Append($"<details><summary>{f.Textures.Count} tekstura: {Rsc7.Format(b)} → {Rsc7.Format(a2)}</summary>");
                    foreach (var t in f.Textures)
                        sb.Append($"<div class=small><code>{H(t.Name)}</code> {H(t.Before)} → {H(t.After)} ({H(t.Method)})</div>");
                    sb.Append("</details>");
                }
                foreach (var l in f.Lods)
                    sb.Append($"<div class=small>LOD {H(l.Level)} <code>{H(l.Drawable)}</code>: {l.TrianglesBefore:N0} → {l.TrianglesAfter:N0} trokuta</div>");
                sb.Append("</td></tr>");
            }
            sb.Append("</table>");

            var failed = r.Files.Where(f => f.Failed).ToList();
            if (failed.Count > 0)
            {
                sb.Append($"<h2>Greške ({failed.Count})</h2><table><tr><th>Fajl</th><th>Greška</th></tr>");
                foreach (var f in failed) sb.Append($"<tr><td>{H(f.RelativePath)}</td><td>{H(f.Error)}</td></tr>");
                sb.Append("</table>");
            }

            sb.Append("<p class=small style=\"margin-top:30px\">Ajdin GTA Optimizer • koristi CodeWalker.Core (dexyfex) • Uvijek testiraj u igri prije puštanja na live server.</p></main></body></html>");
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }

        private static void Card(StringBuilder sb, string k, string v, string d)
        {
            sb.Append($"<div class=\"card\"><div class=\"k\">{H(k)}</div><div class=\"v\">{H(v)}</div><div class=\"d\">{H(d)}</div></div>");
        }
    }
}
