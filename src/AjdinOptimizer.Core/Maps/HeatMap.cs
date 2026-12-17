using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using CodeWalker.GameFiles;
using SharpDX;

namespace AjdinOptimizer.Maps
{
    /// <summary>
    /// Estimates how much custom streaming memory is loaded at every spot of the map.
    /// Sources: every ymap (streaming extents + all assets its entities use, MLO interiors included)
    /// and every ybn (collision bounds). Each asset is counted once per cell, even if several ymaps use it.
    /// </summary>
    public class HeatMap
    {
        public class Source
        {
            public string Resource;
            public string File;
            public float MinX, MinY, MaxX, MaxY;
            public HashSet<string> Assets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        public class CellInfo
        {
            public int X, Y;          // cell index
            public double MiB;
            public List<(string resource, double mib)> Resources = new List<(string, double)>();
            public List<string> Files = new List<string>();
        }

        private readonly ConcurrentBag<Source> sources = new ConcurrentBag<Source>();
        /// <summary>asset key ("resource|name.ext") -> bytes in memory (virtual + physical).</summary>
        private readonly ConcurrentDictionary<string, long> assetBytes = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        /// <summary>resource -> name hash -> asset keys with that file name.</summary>
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<uint, List<string>>> byHash =
            new ConcurrentDictionary<string, ConcurrentDictionary<uint, List<string>>>(StringComparer.OrdinalIgnoreCase);

        public int CellSize { get; set; } = 100;
        public int SourceCount => sources.Count;

        public static string Key(string resource, string fileName) => resource + "|" + fileName.ToLowerInvariant();

        public void RegisterAsset(string resource, string path, long bytes)
        {
            var name = Path.GetFileName(path).ToLowerInvariant();
            var key = Key(resource, name);
            assetBytes[key] = bytes;
            var stem = Path.GetFileNameWithoutExtension(name);
            var dict = byHash.GetOrAdd(resource, _ => new ConcurrentDictionary<uint, List<string>>());
            var list = dict.GetOrAdd(JenkHash.GenHash(stem), _ => new List<string>());
            lock (list) if (!list.Contains(key)) list.Add(key);
        }

        private IEnumerable<string> Lookup(string resource, uint hash, params string[] exts)
        {
            if (hash == 0 || !byHash.TryGetValue(resource, out var dict) || !dict.TryGetValue(hash, out var list)) yield break;
            string[] copy; lock (list) copy = list.ToArray();
            foreach (var k in copy) if (exts.Any(e => k.EndsWith(e, StringComparison.OrdinalIgnoreCase))) yield return k;
        }

        private void AddArchetypeAssets(Source src, string resource, Archetype a, IDictionary<uint, Archetype> archetypes, int depth)
        {
            if (a == null) return;
            var def = a._BaseArchetypeDef;
            foreach (var k in Lookup(resource, def.assetName.Hash, ".ydr", ".yft")) src.Assets.Add(k);
            foreach (var k in Lookup(resource, def.drawableDictionary.Hash, ".ydd")) src.Assets.Add(k);
            foreach (var k in Lookup(resource, def.textureDictionary.Hash, ".ytd")) src.Assets.Add(k);
            foreach (var k in Lookup(resource, def.physicsDictionary.Hash, ".ybn", ".ydd")) src.Assets.Add(k);
            if (a is MloArchetype mlo && depth == 0 && archetypes != null)
            {
                var ents = new List<MCEntityDef>();
                if (mlo.entities != null) ents.AddRange(mlo.entities);
                if (mlo.entitySets != null) foreach (var es in mlo.entitySets) if (es?.Entities != null) ents.AddRange(es.Entities);
                foreach (var e in ents)
                {
                    if (e == null) continue;
                    if (archetypes.TryGetValue(e._Data.archetypeName.Hash, out var ia)) AddArchetypeAssets(src, resource, ia, archetypes, 1);
                }
            }
        }

        public void AddYmap(string resource, string relFile, YmapFile ymap, IDictionary<uint, Archetype> archetypes)
        {
            var md = ymap.CMapData;
            var src = new Source
            {
                Resource = resource,
                File = relFile,
                MinX = md.streamingExtentsMin.X, MinY = md.streamingExtentsMin.Y,
                MaxX = md.streamingExtentsMax.X, MaxY = md.streamingExtentsMax.Y
            };
            foreach (var e in ymap.AllEntities ?? Array.Empty<YmapEntityDef>())
            {
                Archetype a = e.Archetype;
                if (a == null && archetypes != null) archetypes.TryGetValue(e._CEntityDef.archetypeName.Hash, out a);
                if (a != null) AddArchetypeAssets(src, resource, a, archetypes, 0);
            }
            if (src.MaxX > src.MinX && src.MaxY > src.MinY) sources.Add(src);
        }

        public void AddBounds(string resource, string relFile, string path, Vector3 min, Vector3 max)
        {
            var src = new Source { Resource = resource, File = relFile, MinX = min.X, MinY = min.Y, MaxX = max.X, MaxY = max.Y };
            src.Assets.Add(Key(resource, Path.GetFileName(path)));
            if (src.MaxX >= src.MinX && src.MaxY >= src.MinY) sources.Add(src);
        }

        public List<CellInfo> Build()
        {
            const float WorldMin = -6000f, WorldMaxX = 6000f, WorldMaxY = 9000f;
            var cells = new Dictionary<(int, int), List<Source>>();
            foreach (var s in sources)
            {
                int x0 = (int)Math.Floor(Math.Max(WorldMin, s.MinX) / CellSize), x1 = (int)Math.Floor(Math.Min(WorldMaxX, s.MaxX) / CellSize);
                int y0 = (int)Math.Floor(Math.Max(WorldMin, s.MinY) / CellSize), y1 = (int)Math.Floor(Math.Min(WorldMaxY, s.MaxY) / CellSize);
                for (int x = x0; x <= x1; x++)
                    for (int y = y0; y <= y1; y++)
                    {
                        if (!cells.TryGetValue((x, y), out var l)) cells[(x, y)] = l = new List<Source>();
                        l.Add(s);
                    }
            }
            var result = new List<CellInfo>();
            foreach (var kv in cells)
            {
                var assets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in kv.Value) assets.UnionWith(s.Assets);
                long total = 0;
                var perRes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in assets)
                {
                    if (!assetBytes.TryGetValue(a, out long b)) continue;
                    total += b;
                    var res = a.Substring(0, a.IndexOf('|'));
                    perRes[res] = perRes.TryGetValue(res, out var v) ? v + b : b;
                }
                if (total <= 0) continue;
                result.Add(new CellInfo
                {
                    X = kv.Key.Item1,
                    Y = kv.Key.Item2,
                    MiB = total / 1048576.0,
                    Resources = perRes.OrderByDescending(p => p.Value).Select(p => (Path.GetFileName(p.Key), p.Value / 1048576.0)).ToList(),
                    Files = kv.Value.Select(s => s.File).Distinct().Take(30).ToList()
                });
            }
            return result;
        }

        private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        /// <summary>Writes a self-contained interactive HTML heat map (optional background image).</summary>
        public void WriteHtml(string path, List<CellInfo> cells, string backgroundImage = null, float[] imageBounds = null)
        {
            var data = cells.Select(c => new
            {
                x = c.X,
                y = c.Y,
                m = Math.Round(c.MiB, 2),
                r = c.Resources.Take(12).Select(r => new object[] { r.resource, Math.Round(r.mib, 2) }).ToArray(),
                f = c.Files
            }).ToList();
            string json = JsonSerializer.Serialize(data);
            string bg = "";
            if (!string.IsNullOrEmpty(backgroundImage) && File.Exists(backgroundImage))
            {
                var target = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), "ajdin_heatmap_bg" + Path.GetExtension(backgroundImage));
                try { File.Copy(backgroundImage, target, true); bg = Path.GetFileName(target); } catch { }
            }
            var b = imageBounds != null && imageBounds.Length == 4 ? imageBounds : new float[] { -4000, -4500, 4500, 8500 };

            var sb = new StringBuilder();
            sb.Append(@"<!DOCTYPE html><html lang=""bs""><head><meta charset=""utf-8""><title>Ajdin GTA Optimizer - mapa opterećenja</title>
<style>body{margin:0;background:#0f1115;color:#e6e8ee;font:14px Segoe UI,Arial,sans-serif;display:flex;height:100vh}
#wrap{flex:1;position:relative;overflow:hidden}canvas{position:absolute;left:0;top:0;cursor:crosshair}
#side{width:380px;background:#171a21;border-left:1px solid #262b36;padding:18px;overflow:auto}
h1{font-size:18px;margin:0 0 4px}h1 span{color:#ff6a3d}.mut{color:#8b93a7;font-size:12px}
.lg{display:flex;gap:10px;margin:12px 0}.lg div{display:flex;align-items:center;gap:6px;font-size:12px}.lg i{width:14px;height:14px;border-radius:3px;display:inline-block}
table{width:100%;border-collapse:collapse;margin-top:8px}td{padding:4px 2px;border-bottom:1px solid #262b36}td.n{text-align:right;white-space:nowrap}
.top div{padding:5px 0;border-bottom:1px solid #262b36;cursor:pointer}.top div:hover{color:#ff6a3d}</style></head><body>
<div id=""wrap""><canvas id=""c""></canvas></div>
<div id=""side""><h1>MAPA <span>OPTEREĆENJA</span></h1>
<div class=""mut"">Procjena memorije custom asseta (MLO, mapping, propovi, kolizije) koja se učita kad je igrač u kvadratu (" + CellSize + @" m). Vanilla GTA se ne računa. Točkić = zoom, povuci = pomjeranje, klik = detalji.</div>
<div class=""lg""><div><i style=""background:#3ecf8e""></i>&lt; 64 MiB</div><div><i style=""background:#f5b942""></i>64-256</div><div><i style=""background:#ff4d5e""></i>&gt; 256</div></div>
<div id=""info"" class=""mut"">Klikni na kvadrat.</div><h3 style=""font-size:14px;margin-top:22px"">Najteža mjesta</h3><div id=""top"" class=""top""></div></div>
<script>
const C=" + json + @",S=" + CellSize + @",BG='" + bg + @"',B=[" + string.Join(",", b.Select(v => F(v))) + @"];
const L=[['Legion Square',195,-934],['Pillbox bolnica',298,-584],['Mission Row PD',441,-982],['Aerodrom LSIA',-1037,-2737],['Vinewood natpis',711,1198],['Sandy Shores',1853,3686],['Paleto Bay',-275,6230],['Mount Chiliad',501,5604],['Del Perro',-1500,-900],['Luka',900,-3000]];
const cv=document.getElementById('c'),cx=cv.getContext('2d'),wr=document.getElementById('wrap');let sc=1,ox=0,oy=0,img=null,sel=null;
function col(m){return m>256?'#ff4d5e':m>64?'#f5b942':'#3ecf8e'}
function w2s(x,y){const W=B[2]-B[0],H=B[3]-B[1],k=Math.min(cv.width/W,cv.height/H);return[(x-B[0])*k*sc+ox,(B[3]-y)*k*sc+oy,k*sc]}
function draw(){cv.width=wr.clientWidth;cv.height=wr.clientHeight;cx.fillStyle='#0f1115';cx.fillRect(0,0,cv.width,cv.height);
 if(img){const a=w2s(B[0],B[3]),z=w2s(B[2],B[1]);cx.globalAlpha=.55;cx.drawImage(img,a[0],a[1],z[0]-a[0],z[1]-a[1]);cx.globalAlpha=1}
 cx.strokeStyle='#262b36';cx.fillStyle='#596075';cx.font='11px Segoe UI';
 for(let g=-6000;g<=9000;g+=1000){let p=w2s(g,B[1]),q=w2s(g,B[3]);cx.beginPath();cx.moveTo(p[0],p[1]);cx.lineTo(q[0],q[1]);cx.stroke();cx.fillText(g,p[0]+2,cv.height-4);
  p=w2s(B[0],g);q=w2s(B[2],g);cx.beginPath();cx.moveTo(p[0],p[1]);cx.lineTo(q[0],q[1]);cx.stroke();cx.fillText(g,2,p[1]-2)}
 for(const c of C){const p=w2s(c.x*S,(c.y+1)*S);const s=Math.max(1,S*p[2]);cx.globalAlpha=.75;cx.fillStyle=col(c.m);cx.fillRect(p[0],p[1],s,s);cx.globalAlpha=1;
  if(sel===c){cx.strokeStyle='#fff';cx.lineWidth=2;cx.strokeRect(p[0],p[1],s,s);cx.lineWidth=1;cx.strokeStyle='#262b36'}}
 cx.fillStyle='#e6e8ee';for(const l of L){const p=w2s(l[1],l[2]);cx.beginPath();cx.arc(p[0],p[1],3,0,7);cx.fill();cx.fillText(l[0],p[0]+5,p[1]-4)}}
function show(c){sel=c;let h='<b>Kvadrat X '+(c.x*S)+'..'+((c.x+1)*S)+', Y '+(c.y*S)+'..'+((c.y+1)*S)+'</b><br>Ukupno: <b>'+c.m+' MiB</b><table>';
 for(const r of c.r)h+='<tr><td>'+r[0]+'</td><td class=n>'+r[1]+' MiB</td></tr>';h+='</table><div class=mut style=""margin-top:10px"">Fajlovi: '+c.f.join(', ')+'</div>';
 document.getElementById('info').innerHTML=h;draw()}
cv.onclick=e=>{const W=B[2]-B[0],H=B[3]-B[1],k=Math.min(cv.width/W,cv.height/H)*sc;const x=(e.offsetX-ox)/k+B[0],y=B[3]-(e.offsetY-oy)/k;
 const c=C.find(c=>x>=c.x*S&&x<(c.x+1)*S&&y>=c.y*S&&y<(c.y+1)*S);if(c)show(c)};
cv.onwheel=e=>{e.preventDefault();const f=e.deltaY<0?1.25:0.8;ox=e.offsetX-(e.offsetX-ox)*f;oy=e.offsetY-(e.offsetY-oy)*f;sc*=f;draw()};
let dr=null;cv.onmousedown=e=>dr=[e.clientX,e.clientY,ox,oy];window.onmouseup=()=>dr=null;window.onmousemove=e=>{if(dr){ox=dr[2]+e.clientX-dr[0];oy=dr[3]+e.clientY-dr[1];draw()}};
window.onresize=draw;
const t=[...C].sort((a,b)=>b.m-a.m).slice(0,15);document.getElementById('top').innerHTML=t.map((c,i)=>'<div data-i='+C.indexOf(c)+'>'+(i+1)+'. X '+(c.x*S)+', Y '+(c.y*S)+' — <b>'+c.m+' MiB</b> <span class=mut>'+(c.r[0]?c.r[0][0]:'')+'</span></div>').join('')||'<div class=mut>Nema mapa/MLO-a sa poznatim assetima.</div>';
document.querySelectorAll('#top div[data-i]').forEach(d=>d.onclick=()=>show(C[+d.dataset.i]));
if(BG){img=new Image();img.onload=draw;img.src=BG}draw();
</script></body></html>");
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }
    }
}
