using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AjdinOptimizer.Model;
using AjdinOptimizer.Util;

namespace AjdinOptimizer.Validation
{
    /// <summary>
    /// Addon vehicle problems that break spawning or tuning:
    ///  - vehicles.meta modelName without a .yft (does not spawn), txdName without a .ytd (white car)
    ///  - handlingId not defined in any handling.meta
    ///  - the same modelName in two resources
    ///  - modkit id used by two different kits (tuning parts mix between cars)
    ///  - kit referenced in carvariations but defined nowhere
    ///  - meta files present but not registered with data_file in fxmanifest.lua
    /// Files are recognised by their XML root, not by their name.
    /// </summary>
    public class VehicleValidator
    {
        private readonly List<Issue> issues;
        private readonly Func<string, string> rel;

        public VehicleValidator(List<Issue> issues, Func<string, string> relativePath)
        {
            this.issues = issues;
            rel = relativePath;
        }

        private void Add(IssueSeverity sev, string code, string msg, string file)
        {
            lock (issues) issues.Add(new Issue(sev, code, msg, file));
        }

        private class VehDef { public string Model, Txd, Handling, File, Resource; }
        private class KitDef { public string Name, File, Resource; public int Id; }

        private static string Root(string path)
        {
            try
            {
                using (var r = System.Xml.XmlReader.Create(path, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore }))
                {
                    while (r.Read()) if (r.NodeType == System.Xml.XmlNodeType.Element) return r.Name;
                }
            }
            catch { }
            return null;
        }

        public void Validate(IEnumerable<string> allFiles)
        {
            var files = allFiles.ToList();
            var metas = files.Where(f => f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).ToList();
            if (metas.Count == 0) return;

            // assets by resource
            var streamNames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext != ".yft" && ext != ".ytd") continue;
                var root = AssetClassifier.GetResourceRoot(Path.GetDirectoryName(f) ?? "");
                if (!streamNames.TryGetValue(root, out var set)) streamNames[root] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(Path.GetFileNameWithoutExtension(f) + ext);
            }
            var allStream = new HashSet<string>(streamNames.Values.SelectMany(s => s), StringComparer.OrdinalIgnoreCase);

            var vehicles = new List<VehDef>();
            var handlings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var kits = new List<KitDef>();
            var kitRefs = new List<(string kit, string model, string file)>();
            var metaKinds = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase); // resource -> kinds present

            foreach (var m in metas)
            {
                string root = Root(m);
                if (root == null) continue;
                string res = AssetClassifier.GetResourceRoot(Path.GetDirectoryName(m) ?? "");
                XDocument doc;
                try { doc = XDocument.Load(m); } catch { continue; }
                void Kind(string k) { if (!metaKinds.TryGetValue(res, out var l)) metaKinds[res] = l = new List<string>(); if (!l.Contains(k)) l.Add(k); }

                switch (root)
                {
                    case "CVehicleModelInfo__InitDataList":
                        Kind("VEHICLE_METADATA_FILE");
                        foreach (var it in doc.Root.Element("InitDatas")?.Elements("Item") ?? Enumerable.Empty<XElement>())
                        {
                            vehicles.Add(new VehDef
                            {
                                Model = it.Element("modelName")?.Value?.Trim(),
                                Txd = it.Element("txdName")?.Value?.Trim(),
                                Handling = it.Element("handlingId")?.Value?.Trim(),
                                File = m,
                                Resource = res
                            });
                        }
                        break;
                    case "CHandlingDataMgr":
                        Kind("HANDLING_FILE");
                        foreach (var it in doc.Descendants("handlingName")) handlings.Add(it.Value.Trim());
                        break;
                    case "CVehicleModelInfoVarGlobal":
                        Kind("CARCOLS_FILE");
                        foreach (var it in doc.Root.Element("Kits")?.Elements("Item") ?? Enumerable.Empty<XElement>())
                        {
                            var name = it.Element("kitName")?.Value?.Trim();
                            var idAttr = it.Element("id")?.Attribute("value")?.Value;
                            if (name != null && int.TryParse(idAttr, out int id)) kits.Add(new KitDef { Name = name, Id = id, File = m, Resource = res });
                        }
                        break;
                    case "CVehicleModelInfoVariation":
                        Kind("VEHICLE_VARIATION_FILE");
                        foreach (var it in doc.Root.Element("variationData")?.Elements("Item") ?? Enumerable.Empty<XElement>())
                        {
                            var model = it.Element("modelName")?.Value?.Trim();
                            foreach (var k in it.Element("kits")?.Elements("Item") ?? Enumerable.Empty<XElement>())
                            {
                                var kn = k.Value.Trim();
                                if (!string.IsNullOrEmpty(kn) && !kn.Equals("0_default_modkit", StringComparison.OrdinalIgnoreCase)) kitRefs.Add((kn, model, m));
                            }
                        }
                        break;
                }
            }

            // ---- vehicles.meta entries ----
            foreach (var v in vehicles.Where(v => !string.IsNullOrEmpty(v.Model)))
            {
                streamNames.TryGetValue(v.Resource, out var own);
                own ??= new HashSet<string>();
                if (!own.Contains(v.Model + ".yft"))
                {
                    bool elsewhere = allStream.Contains(v.Model + ".yft");
                    Add(elsewhere ? IssueSeverity.Warning : IssueSeverity.Critical, "VEH_NO_MODEL",
                        elsewhere ? $"'{v.Model}': {v.Model}.yft nije u istom resursu kao vehicles.meta (nalazi se u drugom) - radi samo ako se oba resursa pokrenu."
                                  : $"'{v.Model}': u vehicles.meta, ali {v.Model}.yft ne postoji - auto se neće spawnati.", rel(v.File));
                }
                if (!string.IsNullOrEmpty(v.Txd) && !v.Txd.Equals("vehshare", StringComparison.OrdinalIgnoreCase) && !allStream.Contains(v.Txd + ".ytd"))
                    Add(IssueSeverity.Warning, "VEH_NO_TXD", $"'{v.Model}': txdName '{v.Txd}' - {v.Txd}.ytd ne postoji. Teksture iz .ytd fale (bijelo auto) osim ako su sve ugrađene u .yft.", rel(v.File));
                if (!string.IsNullOrEmpty(v.Handling) && handlings.Count > 0 && !handlings.Contains(v.Handling))
                    Add(IssueSeverity.Warning, "VEH_NO_HANDLING", $"'{v.Model}': handlingId '{v.Handling}' ne postoji ni u jednom handling.meta (ako nije vanilla handling, auto vozi pogrešno ili se ne spawna).", rel(v.File));
            }
            foreach (var g in vehicles.Where(v => !string.IsNullOrEmpty(v.Model)).GroupBy(v => v.Model, StringComparer.OrdinalIgnoreCase))
            {
                var res = g.Select(v => v.Resource).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (res.Count > 1)
                    Add(IssueSeverity.Critical, "VEH_DUP_MODEL", $"'{g.Key}' je definisan u {res.Count} resursa ({string.Join(", ", res.Select(Path.GetFileName))}) - učita se samo jedan, drugi se gubi.", rel(g.First().File));
            }

            // ---- modkits ----
            foreach (var g in kits.GroupBy(k => k.Id))
            {
                var names = g.Select(k => k.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (names.Count > 1)
                    Add(IssueSeverity.Critical, "VEH_MODKIT_CONFLICT",
                        $"Modkit ID {g.Key} koriste {names.Count} različita kita ({string.Join(", ", names)}) u {string.Join(", ", g.Select(k => Path.GetFileName(k.Resource)).Distinct())}. Tuning dijelovi se miješaju između auta - daj svakom kitu jedinstven <id value>.",
                        rel(g.First().File));
            }
            var kitNames = new HashSet<string>(kits.Select(k => k.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var r in kitRefs.Where(r => !kitNames.Contains(r.kit)))
                Add(IssueSeverity.Warning, "VEH_KIT_MISSING", $"'{r.model}': carvariations koristi kit '{r.kit}' koji nije definisan ni u jednom carcols.meta - tuning neće raditi.", rel(r.file));

            // ---- fxmanifest data_file ----
            foreach (var kv in metaKinds)
            {
                var manifest = Path.Combine(kv.Key, "fxmanifest.lua");
                if (!File.Exists(manifest)) manifest = Path.Combine(kv.Key, "__resource.lua");
                if (!File.Exists(manifest)) continue;
                string text;
                try { text = File.ReadAllText(manifest); } catch { continue; }
                foreach (var kind in kv.Value)
                {
                    if (!Regex.IsMatch(text, @"data_file\s*\(?\s*['""]" + kind + @"['""]", RegexOptions.IgnoreCase))
                        Add(IssueSeverity.Critical, "VEH_DATAFILE_MISSING", $"Resurs ima {kind} meta fajl, ali fxmanifest nema data_file '{kind}' - meta se ne učitava (auto se ne spawna / tuning ili handling ne radi).", rel(manifest));
                }
            }
        }
    }
}
