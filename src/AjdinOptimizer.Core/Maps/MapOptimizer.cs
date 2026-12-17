using System;
using System.Collections.Generic;
using System.Linq;
using AjdinOptimizer.Model;
using AjdinOptimizer.Settings;
using CodeWalker.GameFiles;
using SharpDX;

namespace AjdinOptimizer.Maps
{
    /// <summary>
    /// YMAP / YTYP (mapping + MLO) optimizations:
    ///  - remove exact duplicate entities (same model, position, rotation, scale)
    ///  - clamp absurd lodDist values of small objects (a 1 m prop visible from 900 m is wasted streaming)
    ///  - recalculate streaming/entity extents when they are broken or oversized
    ///  - report MLO statistics (rooms, portals, entities, entity sets)
    /// </summary>
    public class MapOptimizer
    {
        private readonly OptimizerSettings s;

        public MapOptimizer(OptimizerSettings settings) { s = settings; }

        /// <summary>Max sensible draw distance for an object of this radius.</summary>
        public static float MaxLodDistForRadius(float r)
        {
            if (r <= 0) return float.MaxValue;
            if (r < 1f) return 150f;
            if (r < 3f) return 250f;
            if (r < 8f) return 400f;
            return float.MaxValue; // big objects / buildings: leave the author's choice
        }

        private static bool IsLodName(string n)
        {
            n = (n ?? "").ToLowerInvariant();
            return n.Contains("_lod") || n.StartsWith("lod_") || n.Contains("slod") || n.EndsWith("lod");
        }

        // ------------------------------------------------------------------
        // YTYP
        // ------------------------------------------------------------------

        public bool OptimizeYtyp(YtypFile ytyp, FileReport rep)
        {
            bool changed = false;
            var archs = ytyp.AllArchetypes ?? Array.Empty<Archetype>();
            int clamped = 0;

            foreach (var a in archs)
            {
                if (a == null) continue;
                if (a is MloArchetype mlo)
                {
                    int ents = mlo.entities?.Length ?? 0;
                    int rooms = mlo.rooms?.Length ?? 0;
                    int portals = mlo.portals?.Length ?? 0;
                    int sets = mlo.entitySets?.Length ?? 0;
                    int setEnts = mlo.entitySets?.Sum(es => es?.Entities?.Length ?? 0) ?? 0;
                    rep.AddIssue(IssueSeverity.Info, "MLO_STATS", $"MLO '{a.Name}': {rooms} soba, {portals} portala, {ents} entiteta, {sets} entity setova ({setEnts} entiteta u setovima).");
                    if (ents + setEnts > 1500)
                        rep.AddIssue(IssueSeverity.Warning, "MLO_HEAVY", $"MLO '{a.Name}' ima {ents + setEnts} entiteta - teško za streaming, razmisli o spajanju propova.");
                    if (rooms > 0 && portals == 0)
                        rep.AddIssue(IssueSeverity.Warning, "MLO_NO_PORTALS", $"MLO '{a.Name}' nema portala - occlusion ne radi kako treba.");

                    if (s.ClampLodDistances && mlo.entities != null)
                    {
                        foreach (var e in mlo.entities)
                        {
                            if (e == null) continue;
                            var d = e._Data;
                            if (d.lodDist > 300f && d.numChildren == 0)
                            {
                                d.lodDist = 300f;
                                e._Data = d;
                                clamped++;
                                changed = true;
                            }
                        }
                    }
                    continue;
                }
                if (a is TimeArchetype) continue;

                var def = a._BaseArchetypeDef;
                float max = MaxLodDistForRadius(def.bsRadius);
                if (def.lodDist > max * 1.2f && !IsLodName(a.Name))
                {
                    if (s.ClampLodDistances)
                    {
                        def.lodDist = max;
                        if (def.hdTextureDist > max) def.hdTextureDist = max;
                        a._BaseArchetypeDef = def;
                        a.LodDist = max;
                        clamped++;
                        changed = true;
                    }
                    else
                    {
                        rep.AddIssue(IssueSeverity.Info, "ARCH_LODDIST", $"Archetype '{a.Name}' (radius {def.bsRadius:0.0} m) ima lodDist {def.lodDist:0} - preporučeno do {max:0}.");
                    }
                }
                if (def.hdTextureDist > def.lodDist && def.lodDist > 0 && !changed)
                {
                    rep.AddIssue(IssueSeverity.Info, "ARCH_HDDIST", $"Archetype '{a.Name}': hdTextureDist ({def.hdTextureDist:0}) je veći od lodDist ({def.lodDist:0}).");
                }
            }
            if (clamped > 0) rep.AddAction($"lodDist ograničen na {clamped} archetype/MLO entiteta");
            return changed;
        }

        // ------------------------------------------------------------------
        // YMAP
        // ------------------------------------------------------------------

        public bool OptimizeYmap(YmapFile ymap, IDictionary<uint, Archetype> archetypes, FileReport rep)
        {
            bool changed = false;
            var ents = ymap.AllEntities ?? Array.Empty<YmapEntityDef>();
            var md = ymap.CMapData;

            // CodeWalker cannot write these back - never save such ymaps
            bool unsafeToSave = md.containerLods.Count1 != 0 || md.instancedData.PropInstanceList.Count1 != 0;
            if (unsafeToSave)
            {
                rep.AddIssue(IssueSeverity.Info, "YMAP_READONLY", "Ymap ima containerLods/PropInstanceList - samo analiza (CodeWalker ih ne može sačuvati).");
            }

            // resolve archetypes from the resource's ytyps
            int resolved = 0;
            foreach (var e in ents)
            {
                if (e.Archetype != null) { resolved++; continue; }
                if (archetypes != null && archetypes.TryGetValue(e._CEntityDef.archetypeName.Hash, out var arch))
                {
                    try { e.SetArchetype(arch); resolved++; } catch { }
                }
            }
            bool allResolved = resolved == ents.Length;

            bool hasHierarchy = ents.Any(e => e._CEntityDef.parentIndex >= 0 || e._CEntityDef.numChildren > 0);

            // ---- duplicates ----
            if (s.RemoveDuplicateEntities && !hasHierarchy && !unsafeToSave)
            {
                var seen = new HashSet<(uint, long, long, long, long, long, long, long, long, long)>();
                var dupes = new List<YmapEntityDef>();
                foreach (var e in ents)
                {
                    if (e.MloInstance != null || e.IsMlo) continue;
                    var d = e._CEntityDef;
                    var key = (d.archetypeName.Hash,
                        (long)Math.Round(d.position.X * 100), (long)Math.Round(d.position.Y * 100), (long)Math.Round(d.position.Z * 100),
                        (long)Math.Round(d.rotation.X * 1000), (long)Math.Round(d.rotation.Y * 1000), (long)Math.Round(d.rotation.Z * 1000), (long)Math.Round(d.rotation.W * 1000),
                        (long)Math.Round(d.scaleXY * 1000), (long)Math.Round(d.scaleZ * 1000));
                    if (!seen.Add(key)) dupes.Add(e);
                }
                foreach (var e in dupes) ymap.RemoveEntity(e);
                if (dupes.Count > 0)
                {
                    changed = true;
                    rep.AddAction($"uklonjeno {dupes.Count} duplih entiteta (isti model na istoj poziciji)");
                    rep.AddIssue(IssueSeverity.Warning, "YMAP_DUPES", $"Pronađeno {dupes.Count} duplih entiteta.");
                    ents = ymap.AllEntities ?? Array.Empty<YmapEntityDef>();
                }
            }

            // ---- lodDist ----
            int clamped = 0, huge = 0;
            foreach (var e in ents)
            {
                var d = e._CEntityDef;
                if (d.lodDist > 1500f) huge++;
                if (e.Archetype == null || e.MloInstance != null) continue;
                if (d.lodLevel != rage__eLodType.LODTYPES_DEPTH_HD && d.lodLevel != rage__eLodType.LODTYPES_DEPTH_ORPHANHD) continue;
                if (d.numChildren > 0) continue;
                float scale = Math.Max(1f, Math.Max(d.scaleXY, d.scaleZ));
                float max = MaxLodDistForRadius(e.Archetype.BSRadius * scale);
                if (d.lodDist > max * 1.2f && !IsLodName(e.Archetype.Name))
                {
                    if (s.ClampLodDistances && !unsafeToSave)
                    {
                        d.lodDist = max;
                        e._CEntityDef = d;
                        clamped++;
                        changed = true;
                    }
                }
            }
            if (clamped > 0) rep.AddAction($"lodDist ograničen na {clamped} malih entiteta");
            if (huge > 0) rep.AddIssue(IssueSeverity.Warning, "YMAP_HUGE_LODDIST", $"{huge} entiteta ima lodDist > 1500 m.");

            // ---- extents ----
            var oldSMin = md.streamingExtentsMin; var oldSMax = md.streamingExtentsMax;
            var oldEMin = md.entitiesExtentsMin; var oldEMax = md.entitiesExtentsMax;
            var oldFlags = md.flags; var oldContent = md.contentFlags;
            var size = oldSMax - oldSMin;
            bool oversized = size.X > 3000 || size.Y > 3000;
            bool broken = false;
            foreach (var e in ents)
            {
                var p = e._CEntityDef.position;
                if (p.X < oldSMin.X - 1 || p.Y < oldSMin.Y - 1 || p.Z < oldSMin.Z - 1 || p.X > oldSMax.X + 1 || p.Y > oldSMax.Y + 1 || p.Z > oldSMax.Z + 1)
                { broken = true; break; }
            }
            if (oversized) rep.AddIssue(IssueSeverity.Warning, "YMAP_EXTENTS_BIG", $"Streaming extents su ogromni ({size.X:0} x {size.Y:0} m) - mapa se učitava sa cijele mape i pravi LOD/texture loss.");
            if (broken) rep.AddIssue(IssueSeverity.Warning, "YMAP_EXTENTS_BROKEN", "Neki entiteti su izvan streaming extents - objekti mogu nestajati.");

            if (!unsafeToSave && s.RecalculateExtents && ents.Length > 0 && (changed || oversized || broken))
            {
                if (allResolved)
                {
                    ymap.CalcExtents();
                    ymap.CalcFlags();
                    changed = true;
                    rep.AddAction("streaming/entity extents i flagovi ponovo izračunati");
                }
                else if (broken)
                {
                    // unknown (vanilla) archetypes: only grow the old box so everything is inside
                    ymap.CalcExtents();
                    var n = ymap.CMapData;
                    n.streamingExtentsMin = Vector3.Min(n.streamingExtentsMin, oldSMin);
                    n.streamingExtentsMax = Vector3.Max(n.streamingExtentsMax, oldSMax);
                    n.entitiesExtentsMin = Vector3.Min(n.entitiesExtentsMin, oldEMin);
                    n.entitiesExtentsMax = Vector3.Max(n.entitiesExtentsMax, oldEMax);
                    n.flags = oldFlags; n.contentFlags = oldContent;
                    ymap.CMapData = n;
                    changed = true;
                    rep.AddAction("streaming extents prošireni da obuhvate sve entitete");
                }
                else if (changed)
                {
                    // entities removed / lod clamped but archetypes unknown: keep the (bigger) old extents
                    var n = ymap.CMapData;
                    n.streamingExtentsMin = oldSMin; n.streamingExtentsMax = oldSMax;
                    n.entitiesExtentsMin = oldEMin; n.entitiesExtentsMax = oldEMax;
                    ymap.CMapData = n;
                }
            }

            rep.AddIssue(IssueSeverity.Info, "YMAP_STATS", $"{ents.Length} entiteta ({resolved} poznatih archetypa iz ovog resursa).");
            return changed && !unsafeToSave;
        }
    }
}
