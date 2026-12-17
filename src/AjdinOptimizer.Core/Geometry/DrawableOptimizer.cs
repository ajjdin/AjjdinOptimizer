using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml;
using AjdinOptimizer.Model;
using AjdinOptimizer.Settings;
using CodeWalker.GameFiles;
using SharpDX;

namespace AjdinOptimizer.Geometry
{
    public class LodStats
    {
        public int High, Med, Low, VLow;
        public int Total => High + Med + Low + VLow;
        public string Levels
        {
            get
            {
                var l = new List<string>();
                if (High > 0) l.Add("H");
                if (Med > 0) l.Add("M");
                if (Low > 0) l.Add("L");
                if (VLow > 0) l.Add("VL");
                return string.Join("/", l);
            }
        }
    }

    /// <summary>
    /// Geometry optimizations on CodeWalker drawables (ydr / ydd / yft):
    ///  - generate missing Med / Low / VLow LOD levels from the High level
    ///  - reduce the High level in place (vehicle .yft that is identical to _hi.yft)
    /// </summary>
    public class DrawableOptimizer
    {
        private readonly OptimizerSettings s;

        public DrawableOptimizer(OptimizerSettings settings) { s = settings; }

        /// <summary>
        /// Shaders whose geometry must keep every triangle: breakable / vehicle glass carries shatter data
        /// that refers to the original triangles.
        /// </summary>
        private static readonly HashSet<uint> ProtectedShaders = new HashSet<uint>(new[]
        {
            "vehicle_vehglass", "vehicle_vehglass_inner", "glass_breakable", "glass_breakable_screendooralpha",
            "vehicle_vehglass.sps", "vehicle_vehglass_inner.sps", "glass_breakable.sps", "glass_breakable_screendooralpha.sps"
        }.Select(n => JenkHash.GenHash(n)));

        private static bool IsProtectedGeometry(DrawableBase owner, DrawableGeometry g)
        {
            var shaders = owner?.ShaderGroup?.Shaders?.data_items;
            if (shaders == null || g.ShaderID >= shaders.Length) return false;
            var sh = shaders[g.ShaderID];
            if (sh == null) return false;
            return ProtectedShaders.Contains(sh.Name.Hash) || ProtectedShaders.Contains(sh.FileName.Hash);
        }

        public static int Triangles(DrawableModel[] models)
        {
            if (models == null) return 0;
            int t = 0;
            foreach (var m in models)
            {
                if (m?.Geometries == null) continue;
                foreach (var g in m.Geometries)
                {
                    var idx = g?.IndexBuffer?.Indices;
                    if (idx != null) t += idx.Length / 3;
                }
            }
            return t;
        }

        public static LodStats GetStats(DrawableBase d)
        {
            var m = d?.DrawableModels;
            return new LodStats
            {
                High = Triangles(m?.High),
                Med = Triangles(m?.Med),
                Low = Triangles(m?.Low),
                VLow = Triangles(m?.VLow)
            };
        }

        /// <summary>All drawables inside a fragment (main, array, cloth).</summary>
        public static IEnumerable<DrawableBase> FragmentDrawables(FragType f, bool includeChildren)
        {
            if (f == null) yield break;
            if (f.Drawable != null) yield return f.Drawable;
            var arr = f.DrawableArray?.data_items;
            if (arr != null) foreach (var d in arr) if (d != null) yield return d;
            if (f.DrawableCloth != null) yield return f.DrawableCloth;
            if (includeChildren)
            {
                foreach (var lod in new[] { f.PhysicsLODGroup?.PhysicsLOD1, f.PhysicsLODGroup?.PhysicsLOD2, f.PhysicsLODGroup?.PhysicsLOD3 })
                {
                    var ch = lod?.Children?.data_items;
                    if (ch == null) continue;
                    foreach (var c in ch)
                    {
                        if (c?.Drawable1 != null) yield return c.Drawable1;
                        if (c?.Drawable2 != null) yield return c.Drawable2;
                    }
                }
            }
        }

        private static float Diagonal(DrawableBase d)
        {
            var dx = d.BoundingBoxMax - d.BoundingBoxMin;
            float diag = dx.Length();
            if (diag <= 0.0001f || float.IsNaN(diag)) diag = d.BoundingSphereRadius * 2f;
            if (diag <= 0.0001f || float.IsNaN(diag)) diag = 1f;
            return diag;
        }

        // ------------------------------------------------------------------
        // LOD generation
        // ------------------------------------------------------------------

        /// <summary>Creates Med/Low/VLow levels for a drawable that only has High. Returns true if changed.</summary>
        public bool GenerateLods(DrawableBase d, AssetCategory cat, FileReport rep, string name)
        {
            var dm = d?.DrawableModels;
            if (dm?.High == null || dm.High.Length == 0) return false;
            bool hasMed = (dm.Med?.Length ?? 0) > 0;
            bool hasLow = (dm.Low?.Length ?? 0) > 0;
            bool hasVLow = (dm.VLow?.Length ?? 0) > 0;
            if (hasMed && hasLow && hasVLow) return false;

            int highTris = Triangles(dm.High);
            if (highTris < s.MinTrianglesForLods) return false;

            float diag = Diagonal(d);
            var plan = new List<(string level, float ratio, float err)>();
            if (!hasMed) plan.Add(("Med", s.LodRatioMed, s.LodMaxErrorMed));
            if (!hasLow) plan.Add(("Low", s.LodRatioLow, s.LodMaxErrorLow));
            if (!hasVLow) plan.Add(("VLow", s.LodRatioVLow, s.LodMaxErrorVLow));

            // source for each level = the closest existing better level (High, or the one generated before)
            DrawableModel[] source = hasLow ? dm.Low : (hasMed ? dm.Med : dm.High);
            int sourceTris = Triangles(source);
            bool changed = false;
            var created = new List<string>();

            foreach (var (level, ratio, err) in plan)
            {
                // do not create a level that would sit above an existing better one
                if (level == "Med" && (hasLow || hasVLow)) continue;
                if (level == "Low" && hasVLow) continue;

                source = level == "Med" ? dm.High : (level == "Low" ? (dm.Med ?? dm.High) : (dm.Low ?? dm.Med ?? dm.High));
                sourceTris = Triangles(source);
                int target = Math.Max(16, (int)(highTris * ratio));
                if (target >= sourceTris * 0.92) break; // nothing meaningful to gain

                var models = new List<DrawableModel>();
                int after = 0;
                foreach (var m in source)
                {
                    var clone = CloneModel(m);
                    if (clone == null) { models = null; break; }
                    int mt = Triangles(new[] { m });
                    float localRatio = mt > 0 ? Math.Min(1f, (float)target / sourceTris) : 1f;
                    SimplifyModel(clone, localRatio, err * diag, d);
                    after += Triangles(new[] { clone });
                    models.Add(clone);
                }
                if (models == null) break;
                if (after >= sourceTris * 0.95) break; // simplifier could not reduce (locked mesh)

                var arr = models.ToArray();
                switch (level)
                {
                    case "Med": dm.Med = arr; d.FlagsMed = d.FlagsHigh; hasMed = true; break;
                    case "Low": dm.Low = arr; d.FlagsLow = d.FlagsHigh; hasLow = true; break;
                    case "VLow": dm.VLow = arr; d.FlagsVlow = d.FlagsHigh; hasVLow = true; break;
                }
                lock (rep.Lods) rep.Lods.Add(new LodChange { Drawable = name, Level = level, TrianglesBefore = highTris, TrianglesAfter = after });
                created.Add(level);
                changed = true;
            }

            if (changed)
            {
                d.BuildRenderMasks();
                d.BuildAllModels();
                d.BuildVertexDecls();
                if (d.ShaderGroup != null) d.AssignGeometryShaders(d.ShaderGroup);
                AssignLodDistances(d, cat);
                rep.AddAction($"{name}: generisani LOD nivoi {string.Join(", ", created)}");
            }
            return changed;
        }

        private void AssignLodDistances(DrawableBase d, AssetCategory cat)
        {
            var dm = d.DrawableModels;
            bool med = (dm.Med?.Length ?? 0) > 0, low = (dm.Low?.Length ?? 0) > 0, vlow = (dm.VLow?.Length ?? 0) > 0;

            if (cat == AssetCategory.Vehicle || cat == AssetCategory.VehicleHi)
            {
                // vehicles switch LODs by vehicles.meta <lodDistances>, keep drawable values consistent
                float v = d.LodDistHigh > 0 ? d.LodDistHigh : 9998f;
                if (med && d.LodDistMed <= 0) d.LodDistMed = v;
                if (low && d.LodDistLow <= 0) d.LodDistLow = v;
                if (vlow && d.LodDistVlow <= 0) d.LodDistVlow = v;
                return;
            }

            float orig = d.LodDistHigh > 0 ? d.LodDistHigh : 9998f;
            float r = Math.Max(0.5f, d.BoundingSphereRadius);
            // High stays until ~10x the object radius (min 25 m), the next levels at 2.5x / 5x / 10x of that
            float baseDist = Math.Clamp(r * 10f, 25f, 200f);
            var levels = new List<int> { 0 };
            if (med) levels.Add(1);
            if (low) levels.Add(2);
            if (vlow) levels.Add(3);
            float[] dist = new float[4];
            float[] mult = { 1f, 2.5f, 5f, 10f };
            for (int i = 0; i < levels.Count; i++)
            {
                int l = levels[i];
                dist[l] = (i == levels.Count - 1) ? orig : Math.Min(orig, baseDist * mult[i]);
            }
            d.LodDistHigh = dist[0];
            if (med) d.LodDistMed = dist[1];
            if (low) d.LodDistLow = dist[2];
            if (vlow) d.LodDistVlow = dist[3];
        }

        /// <summary>Deep copy of a model through CodeWalker's own XML (the same path Sollumz imports use).</summary>
        public static DrawableModel CloneModel(DrawableModel m)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("<Item>");
                m.WriteXml(sb, 1);
                sb.AppendLine("</Item>");
                var doc = new XmlDocument();
                doc.LoadXml(sb.ToString());
                var nm = new DrawableModel();
                nm.ReadXml(doc.DocumentElement);
                return nm;
            }
            catch
            {
                return null;
            }
        }

        // ------------------------------------------------------------------
        // in-place reduction
        // ------------------------------------------------------------------

        public bool ReduceLevelInPlace(DrawableBase d, DrawableModel[] models, float ratio, float maxErrorFrac, FileReport rep, string name, string level)
        {
            if (models == null || models.Length == 0) return false;
            int before = Triangles(models);
            float diag = Diagonal(d);
            int after = 0;
            bool any = false;
            foreach (var m in models)
            {
                if (SimplifyModel(m, ratio, maxErrorFrac * diag, d)) any = true;
            }
            after = Triangles(models);
            if (any)
            {
                lock (rep.Lods) rep.Lods.Add(new LodChange { Drawable = name, Level = level + " (in-place)", TrianglesBefore = before, TrianglesAfter = after });
                rep.AddAction($"{name}: {level} smanjen {before:N0} -> {after:N0} trokuta");
            }
            return any;
        }

        /// <summary>Simplifies every geometry of the model to the ratio. Returns true if any geometry changed.</summary>
        public bool SimplifyModel(DrawableModel m, float ratio, double maxError, DrawableBase owner = null)
        {
            if (m?.Geometries == null) return false;
            bool any = false;
            foreach (var g in m.Geometries)
            {
                if (g == null) continue;
                if (IsProtectedGeometry(owner, g)) continue;
                if (SimplifyGeometry(g, ratio, maxError)) any = true;
            }
            return any;
        }

        public bool SimplifyGeometry(DrawableGeometry g, float ratio, double maxError)
        {
            var vd = g.VertexData ?? g.VertexBuffer?.Data1;
            var info = vd?.Info ?? g.VertexBuffer?.Info;
            var idx16 = g.IndexBuffer?.Indices;
            if (vd?.VertexBytes == null || info == null || idx16 == null) return false;
            if (((info.Flags >> (int)VertexSemantics.Position) & 1) == 0) return false;
            if (info.GetComponentType((int)VertexSemantics.Position) != VertexComponentType.Float3) return false;

            // VertexData read from XML (cloned LOD models) has no stride set - take it from the buffer/layout
            int stride = vd.VertexStride;
            if (stride <= 0) stride = g.VertexBuffer?.VertexStride ?? 0;
            if (stride <= 0) stride = info.Stride;
            int vcount = vd.VertexCount;
            if (stride <= 0 || vcount <= 0 || vd.VertexBytes.Length < stride * vcount) return false;
            int tris = idx16.Length / 3;
            if (tris < 24) return false;

            int posOff = info.GetComponentOffset((int)VertexSemantics.Position);
            var pos = new float[vcount * 3];
            for (int v = 0; v < vcount; v++)
            {
                int o = v * stride + posOff;
                pos[v * 3] = BitConverter.ToSingle(vd.VertexBytes, o);
                pos[v * 3 + 1] = BitConverter.ToSingle(vd.VertexBytes, o + 4);
                pos[v * 3 + 2] = BitConverter.ToSingle(vd.VertexBytes, o + 8);
            }
            var idx = new int[idx16.Length - (idx16.Length % 3)];
            for (int i = 0; i < idx.Length; i++) idx[i] = idx16[i];

            // skinned meshes: only merge vertices that follow the same dominant bone
            Func<int, int, bool> compat = null;
            bool hasW = ((info.Flags >> (int)VertexSemantics.BlendWeights) & 1) != 0;
            bool hasI = ((info.Flags >> (int)VertexSemantics.BlendIndices) & 1) != 0;
            if (hasW && hasI)
            {
                int wo = info.GetComponentOffset((int)VertexSemantics.BlendWeights);
                int io = info.GetComponentOffset((int)VertexSemantics.BlendIndices);
                var dom = new int[vcount];
                for (int v = 0; v < vcount; v++)
                {
                    int bw = v * stride + wo, bi = v * stride + io;
                    int best = 0;
                    for (int k = 1; k < 4; k++) if (vd.VertexBytes[bw + k] > vd.VertexBytes[bw + best]) best = k;
                    dom[v] = vd.VertexBytes[bi + best];
                }
                compat = (a, b) => dom[a] == dom[b];
            }

            var opt = new MeshSimplifier.Options
            {
                TargetTriangles = Math.Max(8, (int)(tris * ratio)),
                MaxError = maxError,
                LockBorders = s.LockBorders,
            };
            var res = MeshSimplifier.Simplify(pos, vcount, idx, opt, compat);
            if (res.Triangles <= 0 || res.Triangles >= tris * 0.97) return false;

            // rebuild vertex + index buffers (kept vertices keep their original bytes)
            int nv = res.VertexRemap.Length;
            var nb = new byte[nv * stride];
            for (int i = 0; i < nv; i++)
            {
                Buffer.BlockCopy(vd.VertexBytes, res.VertexRemap[i] * stride, nb, i * stride, stride);
            }
            var ni = new ushort[res.Indices.Length];
            for (int i = 0; i < ni.Length; i++) ni[i] = (ushort)res.Indices[i];

            var data2 = g.VertexBuffer?.Data2;
            vd.VertexBytes = nb;
            vd.VertexCount = nv;
            if (vd.VertexStride <= 0) vd.VertexStride = stride;
            if (data2 != null && !ReferenceEquals(data2, vd) && data2.VertexBytes != null && data2.VertexStride == stride)
            {
                var nb2 = new byte[nv * stride];
                for (int i = 0; i < nv; i++) Buffer.BlockCopy(data2.VertexBytes, res.VertexRemap[i] * stride, nb2, i * stride, stride);
                data2.VertexBytes = nb2;
                data2.VertexCount = nv;
            }
            if (g.VertexBuffer != null) g.VertexBuffer.VertexCount = (uint)nv;
            g.IndexBuffer.Indices = ni;
            g.IndexBuffer.IndicesCount = (uint)ni.Length;
            g.IndicesCount = (uint)ni.Length;
            g.TrianglesCount = (uint)(ni.Length / 3);
            g.VerticesCount = (ushort)nv;
            return true;
        }
    }
}
