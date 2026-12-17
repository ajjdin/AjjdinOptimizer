using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AjdinOptimizer.Geometry;
using AjdinOptimizer.Model;
using AjdinOptimizer.Textures;
using CodeWalker.GameFiles;
using CodeWalker.Utils;

namespace AjdinOptimizer.Report
{
    public class TexturePreview
    {
        public byte[] Bgra;
        public int Width, Height;
        public string Description;
        public string Error;
    }

    /// <summary>One changed texture with the paths of its original and optimized file.</summary>
    public class ChangedTexture
    {
        public string RelativePath;
        public string OriginalFile;
        public string OptimizedFile;
        public TextureChange Change;
        public override string ToString() => $"{RelativePath} › {Change.Name}";
    }

    /// <summary>Before/after support: decode textures from original and optimized files, diff, revert.</summary>
    public static class PreviewService
    {
        public static List<ChangedTexture> GetChanges(RunReport r)
        {
            var list = new List<ChangedTexture>();
            if (r == null || r.AnalyzeOnly) return list;
            foreach (var f in r.Files.Where(f => f.Changed))
            {
                string orig, opt;
                if (!string.IsNullOrEmpty(r.BackupPath))
                {
                    orig = Path.Combine(r.BackupPath, f.RelativePath);
                    opt = Path.Combine(r.InputRoot, f.RelativePath);
                }
                else
                {
                    orig = Path.Combine(r.InputRoot, f.RelativePath);
                    opt = Path.Combine(r.OutputPath, f.RelativePath);
                }
                foreach (var t in f.Textures)
                    list.Add(new ChangedTexture { RelativePath = f.RelativePath, OriginalFile = orig, OptimizedFile = opt, Change = t });
            }
            return list;
        }

        private static string BareName(string name)
        {
            int i = name.LastIndexOf('/');
            return i >= 0 ? name.Substring(i + 1) : name;
        }

        /// <summary>Loads a file and returns every texture dictionary inside it, plus a function that saves it.</summary>
        private static (List<TextureDictionary> dicts, Func<byte[]> save) Open(string path)
        {
            var data = File.ReadAllBytes(path);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var dicts = new List<TextureDictionary>();
            switch (ext)
            {
                case ".ytd":
                    {
                        var f = new YtdFile(); f.Load(data);
                        if (f.TextureDict != null) dicts.Add(f.TextureDict);
                        return (dicts, () => { f.TextureDict.BuildFromTextureList(f.TextureDict.Textures.data_items.ToList()); return f.Save(); });
                    }
                case ".ydr":
                    {
                        var f = new YdrFile(); f.Load(data);
                        var td = f.Drawable?.ShaderGroup?.TextureDictionary; if (td != null) dicts.Add(td);
                        return (dicts, () => f.Save());
                    }
                case ".ydd":
                    {
                        var f = new YddFile(); f.Load(data);
                        foreach (var d in f.DrawableDict?.Drawables?.data_items ?? Array.Empty<Drawable>())
                            if (d?.ShaderGroup?.TextureDictionary != null) dicts.Add(d.ShaderGroup.TextureDictionary);
                        return (dicts, () => f.Save());
                    }
                case ".yft":
                    {
                        var f = new YftFile(); f.Load(data);
                        foreach (var d in DrawableOptimizer.FragmentDrawables(f.Fragment, true))
                            if (d?.ShaderGroup?.TextureDictionary != null && !dicts.Contains(d.ShaderGroup.TextureDictionary)) dicts.Add(d.ShaderGroup.TextureDictionary);
                        return (dicts, () => f.Save());
                    }
            }
            return (dicts, null);
        }

        private static Texture Find(List<TextureDictionary> dicts, string name)
        {
            var n = BareName(name);
            foreach (var td in dicts)
                foreach (var t in td?.Textures?.data_items ?? Array.Empty<Texture>())
                    if (t != null && string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase)) return t;
            return null;
        }

        public static TexturePreview Load(string path, string textureName)
        {
            var p = new TexturePreview();
            try
            {
                if (!File.Exists(path)) { p.Error = "Fajl ne postoji: " + path; return p; }
                var (dicts, _) = Open(path);
                var t = Find(dicts, textureName);
                if (t == null) { p.Error = "Tekstura nije pronađena."; return p; }
                p.Description = TextureTools.Describe(t) + " · " + Util.Rsc7.Format(TextureTools.DataBytes(t));
                if (!TextureTools.CanDecode(t.Format)) { p.Error = "BC7 pregled nije moguć (CodeWalker ne dekodira BC7)."; return p; }
                p.Bgra = DDSIO.GetPixels(t, 0);
                p.Width = t.Width; p.Height = t.Height;
                if (p.Bgra == null) p.Error = "Dekodiranje nije uspjelo.";
            }
            catch (Exception ex) { p.Error = ex.Message; }
            return p;
        }

        /// <summary>Difference image (optimized scaled to the original size), amplified x6, plus PSNR.</summary>
        public static byte[] Diff(TexturePreview a, TexturePreview b, out double psnr)
        {
            psnr = 0;
            if (a?.Bgra == null || b?.Bgra == null) return null;
            var bb = (a.Width == b.Width && a.Height == b.Height) ? b.Bgra : ImageOps.Resize(b.Bgra, b.Width, b.Height, a.Width, a.Height);
            psnr = TextureAnalysis.Compare(a.Bgra, bb, a.Width, a.Height).PsnrRgb;
            var d = new byte[a.Bgra.Length];
            for (int i = 0; i < d.Length; i += 4)
            {
                int e = (Math.Abs(a.Bgra[i] - bb[i]) + Math.Abs(a.Bgra[i + 1] - bb[i + 1]) + Math.Abs(a.Bgra[i + 2] - bb[i + 2])) / 3;
                int v = Math.Min(255, e * 6);
                d[i] = 0; d[i + 1] = (byte)(v > 128 ? (v - 128) * 2 : 0); d[i + 2] = (byte)v; d[i + 3] = 255;
            }
            return d;
        }

        /// <summary>Puts the original version of one texture back into the optimized file.</summary>
        public static bool RevertTexture(ChangedTexture c, out string error)
        {
            error = null;
            try
            {
                var (od, _) = Open(c.OriginalFile);
                var (nd, save) = Open(c.OptimizedFile);
                var ot = Find(od, c.Change.Name);
                var nt = Find(nd, c.Change.Name);
                if (ot == null || nt == null || save == null) { error = "Tekstura nije pronađena u oba fajla."; return false; }
                nt.Width = ot.Width; nt.Height = ot.Height; nt.Depth = ot.Depth; nt.Format = ot.Format;
                nt.Levels = ot.Levels; nt.Stride = ot.Stride; nt.Data.FullData = ot.Data.FullData;
                var bytes = save();
                File.WriteAllBytes(c.OptimizedFile, bytes);
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>Puts the whole original file back.</summary>
        public static bool RevertFile(ChangedTexture c, out string error)
        {
            error = null;
            try { File.Copy(c.OriginalFile, c.OptimizedFile, true); return true; }
            catch (Exception ex) { error = ex.Message; return false; }
        }
    }
}
