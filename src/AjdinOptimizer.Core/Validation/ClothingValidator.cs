using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AjdinOptimizer.Model;
using AjdinOptimizer.Util;
using CodeWalker.GameFiles;
using CodeWalker.Utils;

namespace AjdinOptimizer.Validation
{
    /// <summary>
    /// Finds the clothing mistakes that show up in game:
    ///  - _r model with _uni textures (black clothes / wrong skin) and _u model with race textures
    ///  - ymt flags (propMask 17 = has skin, 1 = no skin) that do not match the files
    ///  - bare legs on a _u lowr (tattoos and skin tone will not work) - measured from geometry + texture
    ///  - missing texture letters, missing textures, numbering gaps, the 128 items limit
    /// Nothing is renamed automatically: every finding says exactly what to change.
    /// </summary>
    public class ClothingValidator
    {
        private const string Comps = "head|berd|hair|uppr|lowr|hand|feet|teef|accs|task|decl|jbib";
        private static readonly Regex YddRx = new Regex(@"^(?<prefix>.*\^)?(?<comp>" + Comps + @")_(?<num>\d{3})_(?<race>[urm])(?:_(?<alt>\d+))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex YtdRx = new Regex(@"^(?<prefix>.*\^)?(?<comp>" + Comps + @")_diff_(?<num>\d{3})_(?<letter>[a-z])_(?<race>[a-z]{3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly List<Issue> issues;
        private readonly Func<string, string> rel;
        private readonly string previewDir;
        public int ModelsChecked { get; private set; }
        public int LegsAnalyzed { get; private set; }

        public ClothingValidator(List<Issue> issues, Func<string, string> relativePath, string previewDir)
        {
            this.issues = issues;
            rel = relativePath;
            this.previewDir = previewDir;
        }

        private void Add(IssueSeverity sev, string code, string msg, string file, string image = null)
        {
            lock (issues) issues.Add(new Issue(sev, code, msg, file) { ImagePath = image });
        }

        private class Ydd { public string Path; public string Race; public int Alt; }
        private class Ytd { public string Path; public char Letter; public string Race; }

        public void Validate(IEnumerable<string> files)
        {
            foreach (var dirGroup in files.GroupBy(f => System.IO.Path.GetDirectoryName(f) ?? "", StringComparer.OrdinalIgnoreCase))
            {
                try { ValidateFolder(dirGroup.ToList()); }
                catch (Exception ex) { Add(IssueSeverity.Info, "CLOTH_CHECK_FAILED", "Provjera odjeće nije uspjela: " + ex.Message, rel(dirGroup.Key)); }
            }
        }

        private void ValidateFolder(List<string> files)
        {
            var ydds = new Dictionary<(string prefix, string comp, int num), List<Ydd>>();
            var ytds = new Dictionary<(string prefix, string comp, int num), List<Ytd>>();
            foreach (var f in files)
            {
                var ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                var n = System.IO.Path.GetFileNameWithoutExtension(f);
                if (ext == ".ydd")
                {
                    var m = YddRx.Match(n);
                    if (!m.Success) continue;
                    var key = (m.Groups["prefix"].Value.ToLowerInvariant(), m.Groups["comp"].Value.ToLowerInvariant(), int.Parse(m.Groups["num"].Value));
                    if (!ydds.TryGetValue(key, out var l)) ydds[key] = l = new List<Ydd>();
                    l.Add(new Ydd { Path = f, Race = m.Groups["race"].Value.ToLowerInvariant(), Alt = m.Groups["alt"].Success ? int.Parse(m.Groups["alt"].Value) : 0 });
                }
                else if (ext == ".ytd")
                {
                    var m = YtdRx.Match(n);
                    if (!m.Success) continue;
                    var key = (m.Groups["prefix"].Value.ToLowerInvariant(), m.Groups["comp"].Value.ToLowerInvariant(), int.Parse(m.Groups["num"].Value));
                    if (!ytds.TryGetValue(key, out var l)) ytds[key] = l = new List<Ytd>();
                    l.Add(new Ytd { Path = f, Letter = char.ToLowerInvariant(m.Groups["letter"].Value[0]), Race = m.Groups["race"].Value.ToLowerInvariant() });
                }
            }
            if (ydds.Count == 0 && ytds.Count == 0) return;

            // ---------- per drawable ----------
            foreach (var kv in ydds)
            {
                var (prefix, comp, num) = kv.Key;
                var main = kv.Value.Where(y => y.Alt == 0).ToList();
                if (main.Count == 0) continue;
                ModelsChecked++;
                string label = $"{comp}_{num:000}";
                string file = rel(main[0].Path);

                if (main.Select(y => y.Race).Distinct().Count() > 1)
                {
                    Add(IssueSeverity.Critical, "CLOTH_U_AND_R", $"{label}: postoji i _u i _r verzija istog modela - igra učita samo jednu. Ostavi jednu.", file);
                    continue;
                }
                string race = main[0].Race;
                ytds.TryGetValue(kv.Key, out var tex);
                tex ??= new List<Ytd>();

                if (tex.Count == 0)
                {
                    Add(IssueSeverity.Warning, "CLOTH_NO_TEXTURE", $"{label}: model nema nijednu teksturu ({comp}_diff_{num:000}_a_{(race == "r" ? "whi" : "uni")}.ytd) - u igri će biti bijel/nevidljiv.", file);
                }
                else
                {
                    var texRaces = tex.Select(t => t.Race).Distinct().ToList();
                    if (race == "r" && texRaces.All(r => r == "uni"))
                        Add(IssueSeverity.Critical, "CLOTH_R_WITH_UNI", $"{label}: model je _r (ima kožu), a teksture su _uni. U igri: crna odjeća ili pogrešna koža/tetovaže. Rješenje: preimenuj teksture u _whi (npr. {comp}_diff_{num:000}_a_whi.ytd) ili model u _u ako nema kože.", file);
                    else if (race == "u" && texRaces.Any(r => r != "uni"))
                        Add(IssueSeverity.Critical, "CLOTH_U_WITH_RACE", $"{label}: model je _u (bez kože), a teksture su _{string.Join("/_", texRaces.Where(r => r != "uni"))}. Igra traži _uni, pa se tekstura neće učitati. Rješenje: preimenuj teksture u _uni ili model u _r.", file);

                    var letters = tex.Select(t => t.Letter).Distinct().OrderBy(c => c).ToList();
                    var missing = new List<char>();
                    for (char c = 'a'; c <= letters.Last(); c++) if (!letters.Contains(c)) missing.Add(c);
                    if (missing.Count > 0)
                        Add(IssueSeverity.Warning, "CLOTH_LETTER_GAP", $"{label}: fale teksture {string.Join(", ", missing)} (ima {string.Join(", ", letters)}). Boje se pomjere i neke se neće vidjeti u shopu - preimenuj po redu a, b, c...", file);
                }

                // bare legs detection
                if (comp == "lowr" && tex.Count > 0)
                {
                    try { CheckLegs(label, main[0].Path, tex.OrderBy(t => t.Letter).First().Path, race == "r", file); }
                    catch (Exception ex) { Add(IssueSeverity.Info, "CLOTH_LEGS_FAILED", $"{label}: provjera nogu nije uspjela ({ex.Message}).", file); }
                }
            }

            // ---------- textures without a model ----------
            foreach (var kv in ytds)
            {
                if (ydds.ContainsKey(kv.Key)) continue;
                var (prefix, comp, num) = kv.Key;
                Add(IssueSeverity.Info, "CLOTH_ORPHAN_TEX", $"{comp}_diff_{num:000}: tekstura bez modela ({comp}_{num:000}_u/_r.ydd ne postoji) - višak koji igrači skidaju.", rel(kv.Value[0].Path));
            }

            // ---------- limits and numbering per collection / component ----------
            foreach (var g in ydds.Keys.GroupBy(k => (k.prefix, k.comp)))
            {
                var nums = g.Select(k => k.num).OrderBy(x => x).ToList();
                string where = string.IsNullOrEmpty(g.Key.prefix) ? g.Key.comp : g.Key.prefix + g.Key.comp;
                if (nums.Count > 128)
                    Add(IssueSeverity.Critical, "CLOTH_LIMIT", $"{where}: {nums.Count} modela - jedan .ymt drži najviše 128 po tipu i spolu. Podijeli u dva resursa.", where);
                var gaps = new List<int>();
                for (int i = 0; i <= nums.Last(); i++) if (!nums.Contains(i)) gaps.Add(i);
                if (gaps.Count > 0 && gaps.Count <= 20)
                    Add(IssueSeverity.Warning, "CLOTH_NUMBER_GAP", $"{where}: fale brojevi {string.Join(", ", gaps.Select(x => x.ToString("000")))} - .ymt broji po redu, pa se modeli iza rupe pomjere.", where);
            }

            // ---------- ymt flags vs files ----------
            foreach (var ymtPath in files.Where(f => f.EndsWith(".ymt", StringComparison.OrdinalIgnoreCase)))
            {
                try { CheckYmt(ymtPath, ydds, ytds); }
                catch (Exception ex) { Add(IssueSeverity.Info, "CLOTH_YMT_FAILED", "Ne mogu pročitati .ymt: " + ex.Message, rel(ymtPath)); }
            }
        }

        private void CheckYmt(string ymtPath, Dictionary<(string prefix, string comp, int num), List<Ydd>> ydds, Dictionary<(string prefix, string comp, int num), List<Ytd>> ytds)
        {
            var data = File.ReadAllBytes(ymtPath);
            if (Rsc7.Read(data).IsResource == false) return;
            var pf = new PedFile();
            RpfFile.LoadResourceFile(pf, data, 2);
            var vi = pf.VariationInfo;
            if (vi?.ComponentData3 == null) return;
            string prefix = (System.IO.Path.GetFileNameWithoutExtension(ymtPath) + "^").ToLowerInvariant();
            string file = rel(ymtPath);

            // component type of every entry of aComponentData3, taken from availComp.
            // (CodeWalker skips entry 0 here and calls it "head" - wrong for addon packs that start with lowr/jbib)
            var compType = new Dictionary<int, int>();
            var ci = vi.ComponentIndices;
            if (ci != null)
                for (int i = 0; i < Math.Min(12, ci.Length); i++)
                    if (ci[i] != 255 && ci[i] < vi.ComponentData3.Length) compType[ci[i]] = i;

            const string alphas = "abcdefghijklmnopqrstuvwxyz";
            for (int cdi = 0; cdi < vi.ComponentData3.Length; cdi++)
            {
                var comp = vi.ComponentData3[cdi];
                if (comp?.DrawblData3 == null || !compType.TryGetValue(cdi, out int ctype)) continue;
                string cname = MCPVComponentData.ComponentTypeNames[ctype];
                int count = comp.DrawblData3.Length;
                for (int di = 0; di < count; di++)
                {
                    var dd = comp.DrawblData3[di];
                    if (dd == null) continue;
                    var key = (prefix, cname, di);
                    int propType = (dd.PropMask >> 4) & 3;
                    bool ymtSkin = propType == 1;
                    string raceTag = propType == 0 ? "u" : propType == 1 ? "r" : "m";
                    string expected = $"{cname}_{di:000}_{raceTag}";
                    string label = $"{cname}_{di:000}";
                    if (!ydds.TryGetValue(key, out var have) || have.All(h => h.Alt != 0))
                    {
                        Add(IssueSeverity.Warning, "CLOTH_YMT_MISSING_FILE", $"{label}: .ymt ga ima, ali fajl {prefix}{expected}.ydd ne postoji - u shopu će biti prazno mjesto.", file);
                        continue;
                    }
                    var mainRace = have.First(h => h.Alt == 0).Race;
                    if (mainRace != raceTag && raceTag != "m")
                    {
                        Add(IssueSeverity.Critical, "CLOTH_YMT_MISMATCH",
                            $"{label}: .ymt kaže da model {(ymtSkin ? "IMA kožu (propMask 17)" : "NEMA kožu (propMask 1)")} pa traži {expected}.ydd, a fajl je _{mainRace}. " +
                            "U igri se ne učita ili je crn. Rješenje: u grzyClothTool podesi 'Has skin' da odgovara i ponovo buildaj.", file);
                    }
                    if (dd.TexData != null && ytds.TryGetValue(key, out var texs))
                    {
                        for (int t = 0; t < dd.TexData.Length && t < 26; t++)
                        {
                            int texId = dd.TexData[t].texId;
                            string race = texId == 0 ? "uni" : texId == 1 ? "whi" : texId == 2 ? "bla" : texId == 3 ? "chi" : texId == 4 ? "lat" : texId == 5 ? "ara" : texId == 8 ? "kor" : texId == 10 ? "pak" : "whi";
                            string tn = $"{cname}_diff_{di:000}_{alphas[t]}_{race}";
                            if (!texs.Any(x => System.IO.Path.GetFileNameWithoutExtension(x.Path).ToLowerInvariant().EndsWith(tn)))
                            {
                                Add(IssueSeverity.Critical, "CLOTH_YMT_TEX_MISMATCH", $"{label}: .ymt traži teksturu {tn}.ytd koja ne postoji (ima: {string.Join(", ", texs.Select(x => System.IO.Path.GetFileNameWithoutExtension(x.Path).Split('^').Last()))}).", file);
                                break;
                            }
                        }
                    }
                }
                // files that the ymt does not know
                foreach (var k in ydds.Keys.Where(k => k.prefix == prefix && k.comp == cname && k.num >= count))
                    Add(IssueSeverity.Warning, "CLOTH_NOT_IN_YMT", $"{cname}_{k.num:000}: fajl postoji, ali .ymt ima samo {count} modela tog tipa - neće se pojaviti u igri.", file);
            }
        }

        private static Texture PickDiffuse(TextureDictionary td)
        {
            var items = td?.Textures?.data_items;
            if (items == null || items.Length == 0) return null;
            return items.FirstOrDefault(t => (t.Name ?? "").ToLowerInvariant().Contains("diff")) ?? items[0];
        }

        private void CheckLegs(string label, string yddPath, string ytdPath, bool hasSkinFlag, string file)
        {
            var ydd = new YddFile();
            ydd.Load(File.ReadAllBytes(yddPath));
            var d = ydd.DrawableDict?.Drawables?.data_items?.FirstOrDefault();
            if (d == null) return;
            var ytd = new YtdFile();
            ytd.Load(File.ReadAllBytes(ytdPath));
            var t = PickDiffuse(ytd.TextureDict);
            if (t == null || t.Format == TextureFormat.D3DFMT_BC7) return;
            int mip = 0;
            while (mip + 1 < t.Levels && Math.Max(t.Width >> mip, t.Height >> mip) > 512) mip++;
            int tw = Math.Max(1, t.Width >> mip), th = Math.Max(1, t.Height >> mip);
            var px = DDSIO.GetPixels(t, mip);
            if (px == null || px.Length < tw * th * 4) return;

            var r = SkinDetector.Analyze(d, px, tw, th);
            LegsAnalyzed++;
            if (r.Verdict == SkinVerdict.NoData) return;
            string share = (r.SkinShare * 100).ToString("0");

            string SavePreview()
            {
                if (string.IsNullOrEmpty(previewDir) || r.Preview == null) return null;
                var p = System.IO.Path.Combine(previewDir, label + "_" + Math.Abs(yddPath.GetHashCode()).ToString("x") + ".png");
                try { Png.WriteBgra(p, r.Preview, r.PreviewW, r.PreviewH); return p; } catch { return null; }
            }

            if (r.Verdict == SkinVerdict.Visible && !hasSkinFlag)
                Add(IssueSeverity.Warning, "CLOTH_LEGS_NO_SKIN",
                    $"{label}: noge su vidljive (~{share}% donjeg dijela nogu je koža), a model je _u. Tetovaže se neće vidjeti i koža neće pratiti boju lika. " +
                    "Rješenje: u grzyClothTool uključi 'Has skin' (postaje _r, _whi, propMask 17) i ponovo buildaj.", file, SavePreview());
            else if (r.Verdict == SkinVerdict.Unsure && !hasSkinFlag)
                Add(IssueSeverity.Info, "CLOTH_LEGS_UNSURE",
                    $"{label}: nisam siguran da li su noge gole (~{share}% boje kože na nogama). Pogledaj sliku: označeno plavo = tkanina, prirodna boja = koža. Ako je šorc/suknja → treba 'Has skin'.", file, SavePreview());
            else if (r.Verdict == SkinVerdict.Covered && hasSkinFlag)
                Add(IssueSeverity.Info, "CLOTH_SKIN_NOT_NEEDED",
                    $"{label}: model je _r (ima kožu), a noge izgledaju pokriveno (~{share}% kože). Ako nema golih dijelova, može biti _u.", file);
        }
    }
}
