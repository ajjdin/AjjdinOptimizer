using System;
using System.Collections.Generic;
using System.Linq;
using AjdinOptimizer.Model;
using AjdinOptimizer.Settings;
using AjdinOptimizer.Util;
using CodeWalker.GameFiles;
using CodeWalker.Utils;

namespace AjdinOptimizer.Textures
{
    /// <summary>
    /// Optimizes every texture of a TextureDictionary (standalone .ytd or embedded in ydr/ydd/yft).
    /// Order of preference for every texture:
    ///   1) nothing to do -> untouched (bit exact)
    ///   2) downscale by dropping the biggest mip levels (lossless, re-uses the original mips)
    ///   3) re-encode with texconv (if available)
    ///   4) re-encode with the built-in BC encoder
    /// </summary>
    public class TextureProcessor
    {
        private readonly OptimizerSettings s;
        private readonly TexconvBridge texconv;
        private readonly TextureRoleMap roles;

        public TextureProcessor(OptimizerSettings settings, TexconvBridge texconv, TextureRoleMap roles = null)
        {
            s = settings;
            this.texconv = texconv;
            this.roles = roles;
        }

        public static IEnumerable<Texture> GetTextures(TextureDictionary td)
        {
            var items = td?.Textures?.data_items;
            if (items == null) yield break;
            foreach (var t in items) if (t != null) yield return t;
        }

        public static long TotalBytes(TextureDictionary td) => GetTextures(td).Sum(t => TextureTools.DataBytes(t));

        /// <summary>Report-only pass: collects issues about the textures.</summary>
        public void Analyze(TextureDictionary td, AssetCategory cat, FileReport rep, string owner = null)
        {
            int cap = s.GetMaxTextureSize(cat);
            foreach (var t in GetTextures(td))
            {
                string n = owner != null ? owner + "/" + t.Name : t.Name;
                if (AssetClassifier.IsProtectedTexture(t.Name) || AssetClassifier.IsLookupShape(t.Width, t.Height))
                {
                    if (t.Name.ToLowerInvariant().StartsWith("script_rt") && TextureTools.IsBlockCompressed(t.Format))
                        rep.AddIssue(IssueSeverity.Warning, "TEX_SCRIPTRT_COMPRESSED", $"'{n}' je script_rt tekstura u kompresovanom formatu ({TextureTools.FormatName(t.Format)}) - FiveM traži da ostane nekompresovana (A8R8G8B8).");
                    continue;
                }
                if (Math.Max(t.Width, t.Height) > cap)
                    rep.AddIssue(IssueSeverity.Warning, "TEX_TOO_BIG", $"'{n}' je {t.Width}x{t.Height}, preporučeno najviše {cap} za ovu kategoriju.");
                if (TextureTools.IsUncompressedColor(t.Format) && t.Width * t.Height >= 128 * 128)
                    rep.AddIssue(IssueSeverity.Warning, "TEX_UNCOMPRESSED", $"'{n}' je nekompresovana ({TextureTools.FormatName(t.Format)}, {Rsc7.Format(TextureTools.DataBytes(t))}) - DXT1/DXT5 je 4-8x manja.");
                if (!ImageOps.IsPow2(t.Width) || !ImageOps.IsPow2(t.Height))
                    rep.AddIssue(IssueSeverity.Info, "TEX_NPOT", $"'{n}' nije power-of-two ({t.Width}x{t.Height}) - može praviti glitcheve.");
                if (t.Levels <= 1 && Math.Min(t.Width, t.Height) >= 64)
                    rep.AddIssue(IssueSeverity.Info, "TEX_NO_MIPS", $"'{n}' nema mipmape - treperi na daljinu i sporije se renderuje.");
            }
        }

        private TextureRole RoleOf(Texture t) => roles != null ? roles.Get(t.Name) : TextureRoleMap.FromName(t.Name);

        private int CapFor(AssetCategory cat, TextureRole role)
        {
            int cap = s.GetMaxTextureSize(cat);
            bool lowImportance = role == TextureRole.Specular || role == TextureRole.Dirt;
            if (lowImportance && s.SpecularScale < 0.999f)
            {
                cap = Math.Max(s.MinTextureSize, (int)(cap * s.SpecularScale));
            }
            return Math.Max(4, cap);
        }

        private struct Plan
        {
            public int W, H;
            public TextureFormat Format;
            public bool WantMips;
            public bool Changed;
            public int SmartHalvings;
        }

        private Plan MakePlan(Texture t, AssetCategory cat, TextureRole role, int extraHalvings, byte[] px)
        {
            var p = new Plan { W = t.Width, H = t.Height, Format = t.Format };

            // power of two fix
            if (s.FixNonPowerOfTwo && (!ImageOps.IsPow2(p.W) || !ImageOps.IsPow2(p.H)) && px != null)
            {
                p.W = ImageOps.NearestPow2(p.W);
                p.H = ImageOps.NearestPow2(p.H);
            }

            // size cap (FiveM practical limit per category)
            int cap = CapFor(cat, role);
            if (Math.Max(t.Width, t.Height) > s.MinTextureSize)
            {
                while (Math.Max(p.W, p.H) > cap && Math.Min(p.W, p.H) > 4)
                {
                    p.W = Math.Max(1, p.W / 2);
                    p.H = Math.Max(1, p.H / 2);
                }
            }

            // smart: halve only while the texture provably has no detail at that resolution
            if (s.SmartDownscale && px != null && extraHalvings == 0 && Math.Max(p.W, p.H) / 2 >= Math.Max(s.MinTextureSize, 256))
            {
                int k = TextureAnalysis.DetailFreeHalvings(px, t.Width, t.Height, Math.Max(s.MinTextureSize, 256), 4,
                    s.SmartMinPsnr, s.SmartMinWorstTiles);
                if (k > 0)
                {
                    int target = Math.Max(t.Width, t.Height) >> k;
                    while (Math.Max(p.W, p.H) > target * 1.1 && Math.Max(p.W, p.H) / 2 >= Math.Max(s.MinTextureSize, 256) && Math.Min(p.W, p.H) > 8)
                    {
                        p.W = Math.Max(1, p.W / 2);
                        p.H = Math.Max(1, p.H / 2);
                        p.SmartHalvings++;
                    }
                }
            }

            // memory budget (only when the user allowed it)
            for (int i = 0; i < extraHalvings; i++)
            {
                if (Math.Max(p.W, p.H) / 2 < Math.Max(s.MinTextureSize, 512) || Math.Min(p.W, p.H) <= 8) break;
                p.W = Math.Max(1, p.W / 2);
                p.H = Math.Max(1, p.H / 2);
            }

            // format
            if (s.CompressUncompressed && TextureTools.IsUncompressedColor(t.Format) && p.W >= 4 && p.H >= 4)
            {
                var alpha = px != null ? ImageOps.AnalyzeAlpha(px) : ImageOps.AlphaKind.Smooth;
                if (t.Format == TextureFormat.D3DFMT_X8R8G8B8) alpha = ImageOps.AlphaKind.Opaque;
                p.Format = alpha == ImageOps.AlphaKind.Opaque ? TextureFormat.D3DFMT_DXT1 : TextureFormat.D3DFMT_DXT5;
            }

            // mips
            p.WantMips = t.Levels > 1 || (s.GenerateMissingMips && Math.Min(p.W, p.H) >= 16);

            bool needsMipsAdded = t.Levels <= 1 && p.WantMips;
            p.Changed = p.W != t.Width || p.H != t.Height || p.Format != t.Format || needsMipsAdded;
            return p;
        }

        /// <summary>
        /// Optimizes all textures. extraHalvings is used by the memory budget loop
        /// (applied only to the textures listed in <paramref name="shrinkOnly"/>, if given).
        /// Returns true if anything changed.
        /// </summary>
        public bool Optimize(TextureDictionary td, AssetCategory cat, FileReport rep, string owner = null,
                             HashSet<Texture> shrinkOnly = null)
        {
            bool any = false;
            foreach (var t in GetTextures(td).ToList())
            {
                int extra = (shrinkOnly != null && shrinkOnly.Contains(t)) ? 1 : 0;
                if (shrinkOnly != null && extra == 0) continue;
                try
                {
                    if (ProcessTexture(t, cat, rep, owner, extra)) any = true;
                }
                catch (Exception ex)
                {
                    rep.AddIssue(IssueSeverity.Warning, "TEX_FAILED", $"Tekstura '{t.Name}' preskočena: {ex.Message}");
                }
            }
            return any;
        }

        private class Snapshot
        {
            public ushort W, H, Stride; public byte Levels; public TextureFormat Format; public byte[] Data;
            public static Snapshot Of(Texture t) => new Snapshot { W = t.Width, H = t.Height, Stride = t.Stride, Levels = t.Levels, Format = t.Format, Data = t.Data.FullData };
            public void RestoreTo(Texture t) { t.Width = W; t.Height = H; t.Stride = Stride; t.Levels = Levels; t.Format = Format; t.Data.FullData = Data; }
        }

        private void Record(FileReport rep, Texture t, string owner, string before, long bytesBefore, IEnumerable<string> methods)
        {
            lock (rep.Textures)
            {
                rep.Textures.Add(new TextureChange
                {
                    Name = owner != null ? owner + "/" + t.Name : t.Name,
                    Before = before,
                    After = TextureTools.Describe(t),
                    BytesBefore = bytesBefore,
                    BytesAfter = TextureTools.DataBytes(t),
                    Method = string.Join(" + ", methods)
                });
            }
        }

        private bool ProcessTexture(Texture t, AssetCategory cat, FileReport rep, string owner, int extraHalvings)
        {
            if (t?.Data?.FullData == null) return false;
            var role = RoleOf(t);
            if (role == TextureRole.Palette || role == TextureRole.Lookup) return false;  // read from the shaders
            if (AssetClassifier.IsProtectedTexture(t.Name)) return false;   // script_rt_*, palettes, LUTs: never touch
            if (AssetClassifier.IsLookupShape(t.Width, t.Height)) return false; // 256x8 style strips = palettes
            if (t.Depth > 1) return false;                                  // volume textures
            if (!TextureTools.HasValidChain(t)) return false;               // unknown layout - leave it

            string before = TextureTools.Describe(t);
            long bytesBefore = TextureTools.DataBytes(t);
            var methods = new List<string>();

            // 1) DXT5/DXT3 whose alpha is fully opaque -> DXT1 (bit exact, half the memory)
            if (s.LosslessTranscode && extraHalvings == 0 &&
                (t.Format == TextureFormat.D3DFMT_DXT5 || t.Format == TextureFormat.D3DFMT_DXT3) &&
                TextureAnalysis.TryTranscodeToDxt1(t))
            {
                methods.Add("DXT5→DXT1 bez gubitka");
            }

            byte[] px = TextureTools.CanDecode(t.Format) ? DDSIO.GetPixels(t, 0) : null;
            if (px != null && px.Length < t.Width * t.Height * 4) px = null;

            // 2) one colour in 2048x2048 -> 4x4 of exactly the same colour
            if (s.ShrinkSolidColor && px != null && extraHalvings == 0 && Math.Max(t.Width, t.Height) > 8 && TextureTools.CanEncode(t.Format)
                && TextureAnalysis.IsSolid(px, 2, out byte cb, out byte cg, out byte cr, out byte ca))
            {
                var solid = new byte[4 * 4 * 4];
                for (int i = 0; i < 16; i++) { solid[i * 4] = cb; solid[i * 4 + 1] = cg; solid[i * 4 + 2] = cr; solid[i * 4 + 3] = ca; }
                var data = TextureTools.EncodeChain(new List<(byte[] px, int w, int h)> { (solid, 4, 4) }, t.Format);
                t.Width = 4; t.Height = 4; t.Levels = 1;
                t.Stride = TextureTools.ComputeStride(t.Format, 4, 4);
                t.Data.FullData = data;
                methods.Add("jednobojna → 4x4");
                Record(rep, t, owner, before, bytesBefore, methods);
                return true;
            }

            var afterLossless = Snapshot.Of(t);
            var plan = MakePlan(t, cat, role, extraHalvings, px);
            if (!plan.Changed)
            {
                if (methods.Count == 0) return false;
                Record(rep, t, owner, before, bytesBefore, methods);
                return true;
            }
            if (plan.SmartHalvings > 0) methods.Add($"bez detalja → /{1 << plan.SmartHalvings}");

            bool normal = role == TextureRole.Normal && s.RenormalizeNormalMips && px != null &&
                          t.Format != TextureFormat.D3DFMT_ATI2 && t.Format != TextureFormat.D3DFMT_ATI1 &&
                          TextureAnalysis.LooksLikeNormalMap(px);
            string method = null;

            // 3) mip drop (lossless) when only the size changes by a power of two
            if (plan.Format == t.Format && t.Levels > 1 && ImageOps.IsPow2(t.Width) && ImageOps.IsPow2(t.Height))
            {
                int k = 0;
                while (k < 12 && Math.Max(1, t.Width >> k) > plan.W) k++;
                if (k > 0 && Math.Max(1, t.Width >> k) == plan.W && Math.Max(1, t.Height >> k) == plan.H && t.Levels - k >= 1)
                {
                    bool keepsEnoughMips = (t.Levels - k) > 1 || !plan.WantMips || Math.Min(plan.W, plan.H) < 16;
                    if (keepsEnoughMips && TextureTools.TryDropTopMips(t, k))
                    {
                        method = "mip-drop";
                    }
                }
            }

            // 4) re-encode (texconv or built-in), then the quality guard
            byte[] target = null;
            if (method == null)
            {
                bool bc = TextureTools.IsBlockCompressed(plan.Format);
                int levels = plan.WantMips ? ImageOps.MipCount(plan.W, plan.H, bc) : 1;
                bool cutout = px != null && ImageOps.IsCutout(px);

                if (s.UseTexconv && texconv != null && texconv.Available && !normal)
                {
                    if (texconv.TryConvert(t, plan.W, plan.H, plan.Format, levels, cutout, out string terr))
                    {
                        method = "texconv";
                    }
                    else if (px == null)
                    {
                        rep.AddIssue(IssueSeverity.Info, "TEX_TEXCONV", $"'{t.Name}': texconv nije uspio ({terr}).");
                    }
                }

                if (method == null)
                {
                    if (px == null || !TextureTools.CanEncode(plan.Format))
                    {
                        if (t.Format == TextureFormat.D3DFMT_BC7)
                            rep.AddIssue(IssueSeverity.Info, "TEX_BC7", $"'{t.Name}' je BC7 bez mipmapa ili NPOT - za ovo stavi texconv.exe u tools folder.");
                        afterLossless.RestoreTo(t);
                        if (methods.Count > 0 && methods[0].StartsWith("DXT5")) { Record(rep, t, owner, before, bytesBefore, methods.Take(1)); return true; }
                        return false;
                    }
                    var resized = ImageOps.Resize(px, t.Width, t.Height, plan.W, plan.H);
                    if (normal && (plan.W != t.Width || plan.H != t.Height)) TextureAnalysis.RenormalizeNormals(resized);
                    var chain = ImageOps.BuildMips(resized, plan.W, plan.H, levels, preserveCoverage: cutout, renormalize: normal);
                    var data = TextureTools.EncodeChain(chain, plan.Format);
                    t.Width = (ushort)plan.W;
                    t.Height = (ushort)plan.H;
                    t.Format = plan.Format;
                    t.Levels = (byte)levels;
                    t.Stride = TextureTools.ComputeStride(plan.Format, plan.W, plan.H);
                    t.Data.FullData = data;
                    target = resized;
                    method = "re-encode" + (cutout ? " (alpha coverage)" : "") + (normal ? " (normal)" : "");
                }

                // quality guard: the new texture must look like the intended result, otherwise keep the original
                if (s.QualityGuard && px != null && TextureTools.CanDecode(t.Format))
                {
                    target ??= ImageOps.Resize(px, afterLossless.W, afterLossless.H, t.Width, t.Height);
                    var outPx = DDSIO.GetPixels(t, 0);
                    var q = TextureAnalysis.Compare(target, outPx, t.Width, t.Height);
                    bool alphaMatters = ImageOps.AnalyzeAlpha(px) != ImageOps.AlphaKind.Opaque;
                    // colour (diffuse / unknown) is judged strictest; normal/spec/dirt errors show up much less
                    // (35 dB on a normal map is about 1-2 degrees of light direction)
                    double relax = (role == TextureRole.Normal || role == TextureRole.Specular || role == TextureRole.Dirt) ? 3.0 : 0.0;
                    double minPsnr = s.QualityMinPsnr - relax, minTiles = s.QualityMinWorstTiles - relax;
                    if (!q.Valid || q.PsnrRgb < minPsnr || q.WorstTilesRgb < minTiles || (alphaMatters && q.PsnrAlpha < s.QualityMinPsnr))
                    {
                        afterLossless.RestoreTo(t);
                        // DXT is too weak for this texture: BC7 has the same size as DXT5 and near-original quality
                        bool wasUncompressed = TextureTools.IsUncompressedColor(afterLossless.Format);
                        if (wasUncompressed && texconv != null && texconv.Available && s.UseTexconv &&
                            texconv.TryConvert(t, plan.W, plan.H, TextureFormat.D3DFMT_BC7, plan.WantMips ? ImageOps.MipCount(plan.W, plan.H, true) : 1, ImageOps.IsCutout(px), out _))
                        {
                            methods.Add("BC7 (DXT bi se vidio)");
                            Record(rep, t, owner, before, bytesBefore, methods);
                            return true;
                        }
                        rep.AddIssue(IssueSeverity.Info, "TEX_QUALITY_KEPT",
                            $"'{t.Name}': nova verzija bi se vidjela (PSNR {q.PsnrRgb:0.0} dB, najgori dio {q.WorstTilesRgb:0.0} dB) - zadržan original." +
                            (wasUncompressed && (texconv == null || !texconv.Available) ? " Sa texconv.exe bi išla u BC7 (4x manja, bez vidljive razlike)." : ""));
                        if (methods.Count > 0 && methods[0].StartsWith("DXT5")) { Record(rep, t, owner, before, bytesBefore, methods.Take(1)); return true; }
                        return false;
                    }
                }
            }

            methods.Add(method);
            Record(rep, t, owner, before, bytesBefore, methods);
            return true;
        }

        /// <summary>Picks the biggest textures that can still be shrunk (for the memory budget loop).</summary>
        public HashSet<Texture> PickForShrink(IEnumerable<Texture> textures, long bytesToSave)
        {
            var set = new HashSet<Texture>();
            long saved = 0;
            foreach (var t in textures
                .Where(t => t?.Data?.FullData != null && !AssetClassifier.IsProtectedTexture(t.Name) && !AssetClassifier.IsLookupShape(t.Width, t.Height))
                .Where(t => { var r = RoleOf(t); return r != TextureRole.Palette && r != TextureRole.Lookup; })
                .Where(t => Math.Max(t.Width, t.Height) / 2 >= Math.Max(s.MinTextureSize, 512) && Math.Min(t.Width, t.Height) > 8)
                .Where(t => TextureTools.CanDecode(t.Format) || t.Levels > 1 || (texconv?.Available ?? false))
                .OrderByDescending(t => TextureTools.DataBytes(t)))
            {
                set.Add(t);
                saved += TextureTools.DataBytes(t) * 3 / 4;
                if (saved >= bytesToSave) break;
            }
            return set;
        }
    }
}
