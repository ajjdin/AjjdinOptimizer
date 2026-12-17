using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AjdinOptimizer.Geometry;
using AjdinOptimizer.Maps;
using AjdinOptimizer.Model;
using AjdinOptimizer.Scripts;
using AjdinOptimizer.Settings;
using AjdinOptimizer.Textures;
using AjdinOptimizer.Util;
using AjdinOptimizer.Validation;
using CodeWalker.GameFiles;

namespace AjdinOptimizer.Engine
{
    public class EngineProgress
    {
        public int Done { get; set; }
        public int Total { get; set; }
        public string CurrentFile { get; set; }
        public double Percent => Total <= 0 ? 0 : 100.0 * Done / Total;
    }

    /// <summary>
    /// Runs the whole pipeline over a folder (server resources folder, one resource, or one file).
    /// </summary>
    public class OptimizerEngine
    {
        public static readonly string[] AssetExtensions = { ".ytd", ".ydr", ".ydd", ".yft", ".ybn", ".ymap", ".ytyp" };
        private static readonly string[] ScriptExtensions = { ".lua" };

        private readonly OptimizerSettings s;
        private readonly TexconvBridge texconv;
        private readonly TextureProcessor tex;
        private readonly DrawableOptimizer geo;
        private readonly MapOptimizer maps;
        private readonly AssetClassifier classifier = new AssetClassifier();
        private readonly TextureRoleMap roles = new TextureRoleMap();
        private readonly HeatMap heat = new HeatMap();

        public event Action<string> Log;
        public event Action<EngineProgress> Progress;

        private string inputRoot;
        private string outputRoot;
        private string backupRoot;
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<uint, Archetype>> archetypesByResource =
            new ConcurrentDictionary<string, ConcurrentDictionary<uint, Archetype>>(StringComparer.OrdinalIgnoreCase);

        public OptimizerEngine(OptimizerSettings settings)
        {
            s = settings;
            texconv = TexconvBridge.Find(settings.TexconvPath);
            tex = new TextureProcessor(s, texconv, roles);
            geo = new DrawableOptimizer(s);
            maps = new MapOptimizer(s);
            RpfManager.IsGen9 = false; // FiveM = legacy (gen8) formats
        }

        public bool TexconvAvailable => texconv.Available;

        private void L(string msg) => Log?.Invoke(msg);

        public static string DefaultOutputFor(string input)
        {
            input = Path.GetFullPath(input).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (File.Exists(input))
                return Path.Combine(Path.GetDirectoryName(input) ?? ".", "optimized");
            return input + "_optimized";
        }

        public RunReport Run(string input, string output, CancellationToken ct = default)
        {
            var report = new RunReport
            {
                InputPath = Path.GetFullPath(input),
                Preset = s.Preset.ToString(),
                AnalyzeOnly = s.AnalyzeOnly
            };

            bool singleFile = File.Exists(input);
            inputRoot = singleFile ? Path.GetDirectoryName(Path.GetFullPath(input)) : Path.GetFullPath(input);
            if (!singleFile && !Directory.Exists(inputRoot)) throw new DirectoryNotFoundException(input);

            if (s.InPlace)
            {
                outputRoot = inputRoot;
                backupRoot = Path.Combine(inputRoot, "_ajdin_backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            }
            else
            {
                outputRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(output) ? DefaultOutputFor(input) : output);
            }
            report.OutputPath = s.AnalyzeOnly ? null : outputRoot;
            report.InputRoot = inputRoot;
            report.BackupPath = s.InPlace && !s.AnalyzeOnly ? backupRoot : null;
            report.ReportDirectory = (s.AnalyzeOnly || s.InPlace) ? inputRoot : outputRoot;

            L($"Ajdin GTA Optimizer - preset {s.Preset}, {(s.AnalyzeOnly ? "samo analiza" : "optimizacija")}");
            L(texconv.Available ? $"texconv: {texconv.ExePath}" : "texconv nije pronađen - koristi se ugrađeni BC enkoder (BC7 teksture se samo smanjuju preko mipmapa).");

            // ---------- collect ----------
            List<string> all;
            if (singleFile) all = new List<string> { Path.GetFullPath(input) };
            else
            {
                all = Directory.EnumerateFiles(inputRoot, "*", SearchOption.AllDirectories)
                    .Where(f => !IsInside(f, outputRoot) || s.InPlace)
                    .Where(f => f.IndexOf("_ajdin_backup_", StringComparison.OrdinalIgnoreCase) < 0)
                    .ToList();
            }
            classifier.Index(all);

            // let CodeWalker resolve hashes back to names (archetype / ymap / texture dictionary names = file names)
            foreach (var f in all)
            {
                var n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                JenkIndex.Ensure(n);
                if (n.EndsWith("_hi")) JenkIndex.Ensure(n.Substring(0, n.Length - 3));
                if (n.EndsWith("+hi")) JenkIndex.Ensure(n.Substring(0, n.Length - 3));
            }

            var assets = all.Where(f => AssetExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
            var scripts = all.Where(f => ScriptExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
            var metas = all.Where(f => Path.GetFileName(f).Equals("vehicles.meta", StringComparison.OrdinalIgnoreCase)).ToList();
            L($"Pronađeno {assets.Count} GTA asseta i {scripts.Count} Lua skripti.");

            FindConflicts(assets, report);

            // heat map: every streamed asset with its memory (updated after optimization)
            heat.CellSize = Math.Max(25, s.HeatMapCellSize);
            foreach (var f in assets)
            {
                try
                {
                    var m = Rsc7.ReadFile(f);
                    heat.RegisterAsset(AssetClassifier.GetResourceRoot(Path.GetDirectoryName(f) ?? ""), f, m.VirtualBytes + m.PhysicalBytes);
                }
                catch { }
            }

            var progress = new EngineProgress { Total = assets.Count + (s.AnalyzeScripts ? scripts.Count : 0) };
            int done = 0;
            void Tick(string f)
            {
                progress.Done = Interlocked.Increment(ref done);
                progress.CurrentFile = f;
                Progress?.Invoke(progress);
            }

            var reports = new ConcurrentBag<FileReport>();
            int threads = Math.Max(1, Math.Min(s.MaxThreads, 6));
            var po = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct };

            // ytyp first (archetypes are needed for ymaps), then ymaps, then models (they tell what every
            // texture is used for), then texture dictionaries and the rest
            bool Is(string f, string e) => f.EndsWith(e, StringComparison.OrdinalIgnoreCase);
            var ytyps = assets.Where(f => Is(f, ".ytyp")).ToList();
            var ymaps = assets.Where(f => Is(f, ".ymap")).ToList();
            var models = assets.Where(f => Is(f, ".ydr") || Is(f, ".ydd") || Is(f, ".yft"))
                .OrderByDescending(f => new FileInfo(f).Length).ToList();
            var rest = assets.Except(ytyps).Except(ymaps).Except(models)
                .OrderByDescending(f => new FileInfo(f).Length) // big files first = better load balancing
                .ToList();

            foreach (var batch in new[] { ytyps, ymaps, models, rest })
            {
                Parallel.ForEach(batch, po, f =>
                {
                    var r = ProcessFile(f);
                    reports.Add(r);
                    Tick(r.RelativePath);
                    if (r.Failed) L($"GREŠKA {r.RelativePath}: {r.Error}");
                    else if (r.Changed) L($"OK  {r.RelativePath}  {Rsc7.Format(r.Before.PhysicalBytes + r.Before.VirtualBytes)} -> {Rsc7.Format(r.After.PhysicalBytes + r.After.VirtualBytes)}");
                });
            }

            // ---------- scripts ----------
            if (s.AnalyzeScripts)
            {
                foreach (var f in scripts)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Rel(f);
                    var name = Path.GetFileName(f).ToLowerInvariant();
                    if (name == "fxmanifest.lua" || name == "__resource.lua") LuaAnalyzer.AnalyzeManifest(f, rel, report.GlobalIssues);
                    else LuaAnalyzer.AnalyzeFile(f, rel, report.GlobalIssues);
                    Tick(rel);
                }
                foreach (var f in metas) MetaAnalyzer.AnalyzeVehiclesMeta(f, Rel(f), report.GlobalIssues);
            }

            report.Files.AddRange(reports.OrderBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase));

            // ---------- error finder ----------
            if (s.ValidateAssets)
            {
                L("Tražim greške (odjeća, auta, meta)...");
                var previewDir = Path.Combine(report.ReportDirectory, "ajdin_previews");
                var cv = new ClothingValidator(report.GlobalIssues, Rel, previewDir);
                try { cv.Validate(all); } catch (Exception ex) { L("Provjera odjeće: " + ex.Message); }
                report.ClothingModelsChecked = cv.ModelsChecked;
                report.LegsAnalyzed = cv.LegsAnalyzed;
                try { new VehicleValidator(report.GlobalIssues, Rel).Validate(all); } catch (Exception ex) { L("Provjera auta: " + ex.Message); }
                if (cv.ModelsChecked > 0) L($"Odjeća: provjereno {cv.ModelsChecked} modela, noge analizirane na {cv.LegsAnalyzed}.");
            }

            // ---------- heat map ----------
            if (s.BuildHeatMap && heat.SourceCount > 0)
            {
                foreach (var fr in report.Files.Where(f => f.Changed && f.After != null))
                {
                    var full = Path.Combine(inputRoot, fr.RelativePath);
                    heat.RegisterAsset(AssetClassifier.GetResourceRoot(Path.GetDirectoryName(full) ?? ""), full, fr.After.VirtualBytes + fr.After.PhysicalBytes);
                }
                try
                {
                    var cells = heat.Build();
                    Directory.CreateDirectory(report.ReportDirectory);
                    report.HeatMapPath = Path.Combine(report.ReportDirectory, "ajdin_heatmap.html");
                    heat.WriteHtml(report.HeatMapPath, cells, s.HeatMapBackground, s.HeatMapImageBounds);
                    foreach (var c in cells.OrderByDescending(c => c.MiB).Take(15))
                        report.HotSpots.Add($"X {c.X * heat.CellSize}..{(c.X + 1) * heat.CellSize}, Y {c.Y * heat.CellSize}..{(c.Y + 1) * heat.CellSize}: {c.MiB:0.0} MiB - " +
                            string.Join(", ", c.Resources.Take(3).Select(r => $"{r.resource} {r.mib:0.0}")));
                    var top = cells.OrderByDescending(c => c.MiB).FirstOrDefault();
                    L($"Mapa opterećenja: {cells.Count} kvadrata" + (top != null ? $", najteži X {top.X * heat.CellSize} Y {top.Y * heat.CellSize}: {top.MiB:0.0} MiB" : "") + $" -> {report.HeatMapPath}");
                }
                catch (Exception ex) { L("Mapa opterećenja nije napravljena: " + ex.Message); }
            }

            // ---------- copy everything else ----------
            if (!s.AnalyzeOnly && !s.InPlace && s.CopyUnchangedFiles)
            {
                var written = new HashSet<string>(report.Files.Where(r => r.Changed).Select(r => r.RelativePath), StringComparer.OrdinalIgnoreCase);
                foreach (var f in all)
                {
                    var rel = Rel(f);
                    if (written.Contains(rel)) continue;
                    var dst = Path.Combine(outputRoot, rel);
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dst));
                        File.Copy(f, dst, true);
                    }
                    catch (Exception ex) { L($"Kopiranje nije uspjelo {rel}: {ex.Message}"); }
                }
            }

            report.Finished = DateTime.Now;
            L($"Gotovo: {report.FilesChanged}/{report.FilesScanned} fajlova promijenjeno, greške: {report.FilesFailed}.");
            L($"Fizička memorija (GPU): {Rsc7.Format(report.PhysicalBefore)} -> {Rsc7.Format(report.PhysicalAfter)}");
            L($"Virtualna memorija: {Rsc7.Format(report.VirtualBefore)} -> {Rsc7.Format(report.VirtualAfter)}");
            L($"Veličina na disku: {Rsc7.Format(report.DiskBefore)} -> {Rsc7.Format(report.DiskAfter)}");
            return report;
        }

        private static bool IsInside(string path, string root)
        {
            if (string.IsNullOrEmpty(root)) return false;
            var p = Path.GetFullPath(path);
            var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }

        private string Rel(string f) => Path.GetRelativePath(inputRoot, f);

        private void FindConflicts(List<string> assets, RunReport report)
        {
            // same streamed name in two resources = only one of them wins in FiveM
            foreach (var g in assets.GroupBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                var resources = g.Select(f => AssetClassifier.GetResourceRoot(Path.GetDirectoryName(f))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (resources.Count < 2) continue;
                // identical content?
                var hashes = g.Select(f => { try { using var sha = SHA1.Create(); using var fs = File.OpenRead(f); return Convert.ToHexString(sha.ComputeHash(fs)); } catch { return Guid.NewGuid().ToString(); } }).Distinct().Count();
                var where = string.Join(", ", resources.Select(r => Path.GetFileName(r)));
                if (hashes == 1)
                    report.GlobalIssues.Add(new Issue(IssueSeverity.Warning, "DUP_ASSET", $"'{g.Key}' je identičan u {resources.Count} resursa ({where}) - duplo skidanje i memorija, ostavi jedan.", g.Key));
                else
                    report.GlobalIssues.Add(new Issue(IssueSeverity.Critical, "ASSET_CONFLICT", $"'{g.Key}' postoji u {resources.Count} resursa sa RAZLIČITIM sadržajem ({where}) - FiveM učita samo jedan, ostali se gube.", g.Key));
            }
        }

        // ------------------------------------------------------------------

        private FileReport ProcessFile(string path)
        {
            var sw = Stopwatch.StartNew();
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var rep = new FileReport
            {
                RelativePath = Rel(path),
                Extension = ext,
                Category = classifier.Classify(path)
            };
            try
            {
                byte[] data = File.ReadAllBytes(path);
                rep.Before = Rsc7.Read(data);
                if (!rep.Before.IsResource)
                {
                    rep.AddIssue(IssueSeverity.Info, "NOT_RSC7", "Nije RSC7 resurs (možda XML ili nekompresovan) - preskočeno.");
                    return rep;
                }
                CheckMemory(rep, rep.Before, "prije");

                byte[] result = Dispatch(ext, path, data, rep, allowLods: true);

                // new LOD levels add geometry memory: never let them push a fine asset over the FiveM limit
                if (result != null && rep.Lods.Any(l => !l.Level.Contains("in-place")))
                {
                    var m = Rsc7.Read(result);
                    bool physOver = m.PhysicalMiB > s.WarnMemoryMiB && rep.Before.PhysicalMiB <= s.WarnMemoryMiB;
                    bool virtOver = m.VirtualMiB > s.WarnMemoryMiB && rep.Before.VirtualMiB <= s.WarnMemoryMiB;
                    if (physOver || virtOver)
                    {
                        rep.ResetForRetry();
                        CheckMemory(rep, rep.Before, "prije");
                        result = Dispatch(ext, path, data, rep, allowLods: false);
                        rep.AddIssue(IssueSeverity.Info, "LOD_SKIPPED_BUDGET", $"LOD-ovi nisu dodani jer bi asset prešao {s.WarnMemoryMiB:0} MiB ({m.PhysicalMiB:0.0} fizičke / {m.VirtualMiB:0.0} virtualne).");
                    }
                }

                if (result != null && !s.AnalyzeOnly)
                {
                    var after = Rsc7.Read(result);
                    bool geometryAdded = rep.Lods.Count > 0;
                    long beforeMem = rep.Before.PhysicalBytes + rep.Before.VirtualBytes;
                    long afterMem = after.PhysicalBytes + after.VirtualBytes;
                    if (s.KeepOriginalIfBigger && !geometryAdded && afterMem > beforeMem && ext != ".ymap" && ext != ".ytyp")
                    {
                        rep.AddIssue(IssueSeverity.Info, "KEPT_ORIGINAL", "Rezultat bi bio veći od originala - original zadržan.");
                    }
                    else if (!Verify(ext, result, out string verr))
                    {
                        rep.AddIssue(IssueSeverity.Warning, "VERIFY_FAILED", "Provjera novog fajla nije prošla (" + verr + ") - original zadržan.");
                    }
                    else
                    {
                        WriteResult(path, result);
                        rep.After = after;
                        rep.Changed = true;
                        CheckMemory(rep, after, "poslije");
                        PruneResolved(rep);
                    }
                }
            }
            catch (Exception ex)
            {
                rep.Failed = true;
                rep.Error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                rep.Seconds = sw.Elapsed.TotalSeconds;
            }
            return rep;
        }

        private byte[] Dispatch(string ext, string path, byte[] data, FileReport rep, bool allowLods)
        {
            switch (ext)
            {
                case ".ytd": return ProcessYtd(data, rep);
                case ".ydr": return ProcessYdr(data, rep, allowLods);
                case ".ydd": return ProcessYdd(data, rep, allowLods);
                case ".yft": return ProcessYft(path, data, rep, allowLods);
                case ".ytyp": return ProcessYtyp(path, data, rep);
                case ".ymap": return ProcessYmap(path, data, rep);
                case ".ybn": ProcessYbn(path, data, rep); return null;
                default: return null;
            }
        }

        /// <summary>Removes "before" issues that the optimization fixed, so the report lists only what is left.</summary>
        private static void PruneResolved(FileReport rep)
        {
            var texNames = new HashSet<string>(rep.Textures.Select(t => "'" + t.Name + "'"));
            bool lodsAdded = rep.Lods.Any(l => !l.Level.Contains("in-place"));
            bool reduced = rep.Lods.Any(l => l.Level.Contains("in-place"));
            bool extents = rep.Actions.Any(a => a.Contains("extents"));
            bool dupes = rep.Actions.Any(a => a.Contains("duplih"));
            lock (rep.Issues)
            {
                rep.Issues.RemoveAll(i =>
                    (i.Code.StartsWith("TEX_") && texNames.Any(n => i.Message.StartsWith(n))) ||
                    (i.Code == "NO_LODS" && lodsAdded) ||
                    (i.Code == "VEH_SAME_AS_HI" && reduced) ||
                    ((i.Code == "YMAP_EXTENTS_BIG" || i.Code == "YMAP_EXTENTS_BROKEN") && extents) ||
                    (i.Code == "YMAP_DUPES" && dupes));
            }
        }

        private void CheckMemory(FileReport rep, ResourceMemory m, string when)
        {
            if (when != "prije" && when != "poslije") return;
            double warn = s.WarnMemoryMiB;
            string label = when == "prije" ? "" : " (i poslije optimizacije)";
            if (when == "poslije")
            {
                // remove the "before" memory warnings if the file is fine now
                lock (rep.Issues) rep.Issues.RemoveAll(i => i.Code == "MEM_PHYSICAL" || i.Code == "MEM_VIRTUAL");
            }
            if (m.PhysicalMiB > warn)
                rep.AddIssue(m.PhysicalMiB > warn * 2 ? IssueSeverity.Critical : IssueSeverity.Warning, "MEM_PHYSICAL",
                    $"Koristi {m.PhysicalMiB:0.0} MiB fizičke (GPU) memorije{label} - FiveM: 'Oversized assets can and WILL lead to streaming issues'.");
            if (m.VirtualMiB > warn)
                rep.AddIssue(m.VirtualMiB > warn * 2 ? IssueSeverity.Critical : IssueSeverity.Warning, "MEM_VIRTUAL",
                    $"Koristi {m.VirtualMiB:0.0} MiB virtualne memorije{label} (geometrija/kolizija) - limit je ~16 MiB.");
        }

        private void WriteResult(string srcPath, byte[] data)
        {
            var rel = Rel(srcPath);
            if (s.InPlace)
            {
                var bak = Path.Combine(backupRoot, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(bak));
                if (!File.Exists(bak)) File.Copy(srcPath, bak, false);
                File.WriteAllBytes(srcPath, data);
            }
            else
            {
                var dst = Path.Combine(outputRoot, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                File.WriteAllBytes(dst, data);
            }
        }

        /// <summary>Re-load the produced bytes with CodeWalker to make sure the file is readable.</summary>
        private static bool Verify(string ext, byte[] data, out string error)
        {
            error = null;
            try
            {
                switch (ext)
                {
                    case ".ytd": { var f = new YtdFile(); f.Load(data); if (f.TextureDict == null) { error = "prazan TextureDict"; return false; } break; }
                    case ".ydr": { var f = new YdrFile(); f.Load(data); if (f.Drawable == null) { error = "prazan Drawable"; return false; } break; }
                    case ".ydd": { var f = new YddFile(); f.Load(data); if (f.DrawableDict == null) { error = "prazan DrawableDict"; return false; } break; }
                    case ".yft": { var f = new YftFile(); f.Load(data); if (f.Fragment == null) { error = "prazan Fragment"; return false; } break; }
                    case ".ymap": { var f = new YmapFile(); f.Load(data); break; }
                    case ".ytyp": { var f = new YtypFile(); f.Load(data); break; }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool IsGen9(FileReport rep, int legacyVersion)
        {
            if (rep.Before.Version != legacyVersion)
            {
                rep.AddIssue(IssueSeverity.Warning, "GEN9", $"Verzija resursa {rep.Before.Version} (očekivano {legacyVersion}) - vjerovatno GTA V Enhanced format, FiveM koristi Legacy. Preskočeno.");
                return true;
            }
            return false;
        }

        // ------------------------------------------------------------------
        // textures helper: optimize + fit budget, rebuilding the file to measure real memory
        // ------------------------------------------------------------------

        private byte[] OptimizeTexturesWithBudget(IList<(TextureDictionary td, string owner)> dicts, AssetCategory cat, FileReport rep, Func<byte[]> build, ref bool changed)
        {
            if (s.OptimizeTextures)
            {
                foreach (var (td, owner) in dicts)
                    if (tex.Optimize(td, cat, rep, owner)) changed = true;
            }

            byte[] bytes = (changed || (s.OptimizeTextures && s.FitMemoryBudget)) ? build() : null;

            if (s.OptimizeTextures && !s.FitMemoryBudget)
            {
                // the agreed rule: textures with real detail are never shrunk automatically - only reported
                long budget = (long)(s.PhysicalBudgetMiB * 1048576.0);
                var mem = bytes != null ? Rsc7.Read(bytes) : rep.Before;
                if (mem.PhysicalBytes > budget)
                {
                    var allTex = dicts.SelectMany(d => TextureProcessor.GetTextures(d.td)).ToList();
                    long texBytes = allTex.Sum(t => TextureTools.DataBytes(t));
                    if (texBytes >= mem.PhysicalBytes / 2)
                    {
                        var pick = tex.PickForShrink(allTex, mem.PhysicalBytes - budget);
                        if (pick.Count > 0)
                        {
                            long save = pick.Sum(t => TextureTools.DataBytes(t) * 3 / 4);
                            var list = string.Join(", ", pick.Take(8).Select(t => $"{t.Name} {t.Width}→{t.Width / 2}"));
                            rep.AddIssue(IssueSeverity.Warning, "BUDGET_SUGGEST",
                                $"Asset je {mem.PhysicalMiB:0.0} MiB (limit {s.PhysicalBudgetMiB:0.#}). Teksture imaju pravi detalj pa ih program nije sam smanjio. " +
                                $"Da stane ispod limita treba smanjiti: {list}{(pick.Count > 8 ? " ..." : "")} (ušteda ~{Rsc7.Format(save)}). " +
                                "Ako želiš, uključi 'Dozvoli smanjivanje za budžet' za ovaj asset.");
                        }
                    }
                }
            }

            if (bytes == null) return null;

            if (s.OptimizeTextures && s.FitMemoryBudget)
            {
                long budget = (long)(s.PhysicalBudgetMiB * 1048576.0);
                for (int iter = 0; iter < 10; iter++)
                {
                    var mem = Rsc7.Read(bytes);
                    if (mem.PhysicalBytes <= budget) break;
                    var allTex = dicts.SelectMany(d => TextureProcessor.GetTextures(d.td)).ToList();
                    long texBytes = allTex.Sum(t => TextureTools.DataBytes(t));
                    if (texBytes < mem.PhysicalBytes / 2)
                    {
                        rep.AddIssue(IssueSeverity.Info, "BUDGET_GEOMETRY", $"Većinu memorije ({Rsc7.Format(mem.PhysicalBytes - texBytes)}) troši geometrija, ne teksture - teksture se ne smanjuju dalje.");
                        break;
                    }
                    long toSave = mem.PhysicalBytes - budget;
                    var pick = tex.PickForShrink(allTex, toSave);
                    if (pick.Count == 0)
                    {
                        rep.AddIssue(IssueSeverity.Info, "BUDGET_LIMIT", "Teksture su već na minimumu - budžet se ne može postići samo teksturama (podijeli YTD ili smanji geometriju).");
                        break;
                    }
                    bool any = false;
                    foreach (var (td, owner) in dicts)
                        if (tex.Optimize(td, cat, rep, owner, pick)) any = true;
                    if (!any) break;
                    changed = true;
                    bytes = build();
                }
            }
            return changed ? bytes : null;
        }

        private static List<(TextureDictionary, string)> EmbeddedDicts(IEnumerable<DrawableBase> drawables)
        {
            var list = new List<(TextureDictionary, string)>();
            var seen = new HashSet<TextureDictionary>();
            foreach (var d in drawables)
            {
                var td = d?.ShaderGroup?.TextureDictionary;
                if (td?.Textures?.data_items == null || td.Textures.data_items.Length == 0) continue;
                if (!seen.Add(td)) continue;
                list.Add((td, DrawableName(d)));
            }
            return list;
        }

        public static string DrawableName(DrawableBase d)
        {
            if (d is Drawable dr && !string.IsNullOrEmpty(dr.Name)) return dr.Name;
            if (d is FragDrawable fd && !string.IsNullOrEmpty(fd.Name)) return fd.Name;
            return "drawable";
        }

        private void AnalyzeDrawable(DrawableBase d, AssetCategory cat, FileReport rep, string name)
        {
            var st = DrawableOptimizer.GetStats(d);
            rep.TrianglesHigh += st.High;
            rep.TrianglesAllLods += st.Total;
            rep.LodLevels = string.IsNullOrEmpty(rep.LodLevels) ? st.Levels : rep.LodLevels;
            int warn = cat == AssetCategory.Vehicle || cat == AssetCategory.VehicleHi ? s.WarnVehicleTriangles
                     : cat == AssetCategory.Clothing || cat == AssetCategory.Ped ? s.WarnClothingTriangles
                     : s.WarnPropTriangles;
            if (st.High > warn)
                rep.AddIssue(IssueSeverity.Warning, "POLY_HIGH", $"'{name}' ima {st.High:N0} trokuta u High LOD-u (preporuka do {warn:N0}).");
            if (st.High >= s.MinTrianglesForLods && st.Med == 0 && st.Low == 0 && st.VLow == 0 &&
                cat != AssetCategory.Clothing && cat != AssetCategory.Ped && cat != AssetCategory.VehicleHi)
                rep.AddIssue(IssueSeverity.Warning, "NO_LODS", $"'{name}' nema LOD nivoa - isti broj poligona se crta i na 500 m.");
        }

        // ------------------------------------------------------------------
        // per type
        // ------------------------------------------------------------------

        private byte[] ProcessYtd(byte[] data, FileReport rep)
        {
            if (IsGen9(rep, 13)) return null;
            var ytd = new YtdFile();
            ytd.Load(data);
            var td = ytd.TextureDict;
            if (td == null) return null;
            rep.TextureCount = TextureProcessor.GetTextures(td).Count();
            tex.Analyze(td, rep.Category, rep);
            if (s.AnalyzeOnly) return null;

            bool changed = false;
            var dicts = new List<(TextureDictionary, string)> { (td, null) };
            var result = OptimizeTexturesWithBudget(dicts, rep.Category, rep, () => { td.BuildFromTextureList(TextureProcessor.GetTextures(td).ToList()); return ytd.Save(); }, ref changed);
            return result;
        }

        private byte[] ProcessYdr(byte[] data, FileReport rep, bool allowLods)
        {
            if (IsGen9(rep, 165)) return null;
            var ydr = new YdrFile();
            ydr.Load(data);
            var d = ydr.Drawable;
            if (d == null) return null;
            var name = d.Name ?? Path.GetFileNameWithoutExtension(rep.RelativePath);
            roles.Register(d);
            AnalyzeDrawable(d, rep.Category, rep, name);
            var dicts = EmbeddedDicts(new DrawableBase[] { d });
            rep.TextureCount = dicts.Sum(x => TextureProcessor.GetTextures(x.Item1).Count());
            foreach (var (td, owner) in dicts) tex.Analyze(td, rep.Category, rep, owner);
            if (s.AnalyzeOnly) return null;

            bool changed = false;
            if (allowLods && s.LodsEnabledFor(rep.Category))
            {
                if (geo.GenerateLods(d, rep.Category, rep, name)) changed = true;
            }
            var result = OptimizeTexturesWithBudget(dicts, rep.Category, rep, () => ydr.Save(), ref changed);
            if (result == null && changed) result = ydr.Save();
            return result;
        }

        private byte[] ProcessYdd(byte[] data, FileReport rep, bool allowLods)
        {
            if (IsGen9(rep, 165)) return null;
            var ydd = new YddFile();
            ydd.Load(data);
            var drawables = ydd.DrawableDict?.Drawables?.data_items ?? Array.Empty<Drawable>();
            foreach (var d in drawables) { roles.Register(d); AnalyzeDrawable(d, rep.Category, rep, d.Name ?? "drawable"); }
            var dicts = EmbeddedDicts(drawables);
            rep.TextureCount = dicts.Sum(x => TextureProcessor.GetTextures(x.Item1).Count());
            if (dicts.Count > 0 && rep.Category == AssetCategory.Clothing)
                rep.AddIssue(IssueSeverity.Info, "YDD_EMBEDDED_TEX", "YDD ima ugrađene teksture - za odjeću je bolje da su u zasebnom _diff YTD fajlu.");
            foreach (var (td, owner) in dicts) tex.Analyze(td, rep.Category, rep, owner);
            if (s.AnalyzeOnly) return null;

            bool changed = false;
            if (allowLods && s.LodsEnabledFor(rep.Category))
            {
                foreach (var d in drawables)
                    if (geo.GenerateLods(d, rep.Category, rep, d.Name ?? "drawable")) changed = true;
            }
            var result = OptimizeTexturesWithBudget(dicts, rep.Category, rep, () => ydd.Save(), ref changed);
            if (result == null && changed) result = ydd.Save();
            return result;
        }

        private byte[] ProcessYft(string path, byte[] data, FileReport rep, bool allowLods)
        {
            if (IsGen9(rep, 162)) return null;
            var yft = new YftFile();
            yft.Load(data);
            var frag = yft.Fragment;
            if (frag == null) return null;
            var drawables = DrawableOptimizer.FragmentDrawables(frag, includeChildren: true).ToList();
            foreach (var d in drawables) roles.Register(d);
            var main = frag.Drawable;
            var name = Path.GetFileNameWithoutExtension(path);
            if (main != null) AnalyzeDrawable(main, rep.Category, rep, name);
            var dicts = EmbeddedDicts(drawables);
            rep.TextureCount = dicts.Sum(x => TextureProcessor.GetTextures(x.Item1).Count());
            foreach (var (td, owner) in dicts) tex.Analyze(td, rep.Category, rep, owner);

            // compare with _hi.yft
            int hiTris = -1;
            if (rep.Category == AssetCategory.Vehicle)
            {
                var hiPath = Path.Combine(Path.GetDirectoryName(path) ?? "", name + "_hi.yft");
                if (File.Exists(hiPath))
                {
                    try
                    {
                        var hi = new YftFile();
                        hi.Load(File.ReadAllBytes(hiPath));
                        hiTris = DrawableOptimizer.Triangles(hi.Fragment?.Drawable?.DrawableModels?.High);
                    }
                    catch { }
                }
                int myTris = DrawableOptimizer.Triangles(main?.DrawableModels?.High);
                if (hiTris > 0 && myTris > 0 && Math.Abs(hiTris - myTris) <= Math.Max(10, hiTris / 50))
                    rep.AddIssue(IssueSeverity.Warning, "VEH_SAME_AS_HI", $"{name}.yft ima isti model kao {name}_hi.yft ({myTris:N0} trokuta) - običan .yft treba biti lakši.");
                else hiTris = -1;
            }
            if (s.AnalyzeOnly) return null;

            bool changed = false;
            if (main != null && s.OptimizeGeometry)
            {
                if (hiTris > 0 && s.ReduceVehicleNonHi)
                {
                    if (geo.ReduceLevelInPlace(main, main.DrawableModels?.High, s.VehicleNonHiRatio, s.LodMaxErrorMed, rep, name, "High")) changed = true;
                }
                if (allowLods && s.LodsEnabledFor(rep.Category) && rep.Category != AssetCategory.VehicleHi)
                {
                    if (geo.GenerateLods(main, rep.Category, rep, name)) changed = true;
                }
            }
            var result = OptimizeTexturesWithBudget(dicts, rep.Category, rep, () => yft.Save(), ref changed);
            if (result == null && changed) result = yft.Save();
            return result;
        }

        private byte[] ProcessYtyp(string path, byte[] data, FileReport rep)
        {
            var ytyp = new YtypFile();
            ytyp.Load(data);
            bool changed = false;
            if (s.OptimizeMaps)
            {
                // analysis always, modification only when not AnalyzeOnly
                var tmp = s.AnalyzeOnly ? s.Clone() : s;
                if (s.AnalyzeOnly) { tmp.ClampLodDistances = false; }
                changed = new MapOptimizer(tmp).OptimizeYtyp(ytyp, rep);
            }
            // register archetypes for the ymaps of this resource (after the lodDist changes)
            var root = AssetClassifier.GetResourceRoot(Path.GetDirectoryName(path) ?? "");
            var dict = archetypesByResource.GetOrAdd(root, _ => new ConcurrentDictionary<uint, Archetype>());
            foreach (var a in ytyp.AllArchetypes ?? Array.Empty<Archetype>())
            {
                if (a == null) continue;
                dict[a._BaseArchetypeDef.name.Hash] = a;
            }
            if (s.AnalyzeOnly || !changed) return null;
            return ytyp.Save();
        }

        private void ProcessYbn(string path, byte[] data, FileReport rep)
        {
            if (!s.BuildHeatMap) return;
            var ybn = new YbnFile();
            ybn.Load(data);
            var b = ybn.Bounds;
            if (b == null) return;
            var root = AssetClassifier.GetResourceRoot(Path.GetDirectoryName(path) ?? "");
            heat.AddBounds(root, rep.RelativePath, path, b.BoxMin, b.BoxMax);
        }

        private byte[] ProcessYmap(string path, byte[] data, FileReport rep)
        {
            var ymap = new YmapFile();
            ymap.Load(data);
            var root = AssetClassifier.GetResourceRoot(Path.GetDirectoryName(path) ?? "");
            archetypesByResource.TryGetValue(root, out var archs);
            if (!s.OptimizeMaps)
            {
                if (s.BuildHeatMap) heat.AddYmap(root, rep.RelativePath, ymap, archs);
                return null;
            }
            var tmp = s;
            if (s.AnalyzeOnly)
            {
                tmp = s.Clone();
                tmp.ClampLodDistances = false;
                tmp.RemoveDuplicateEntities = false;
                tmp.RecalculateExtents = false;
            }
            bool changed = new MapOptimizer(tmp).OptimizeYmap(ymap, archs, rep);
            if (s.BuildHeatMap) heat.AddYmap(root, rep.RelativePath, ymap, archs);
            if (s.AnalyzeOnly || !changed) return null;
            return ymap.Save();
        }
    }
}
