using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AjdinOptimizer.Settings;

namespace AjdinOptimizer.Util
{
    /// <summary>
    /// Decides what an asset is (vehicle, clothing, map, prop ...) from its name and its neighbours.
    /// </summary>
    public class AssetClassifier
    {
        private static readonly Regex ClothingRx = new Regex(
            @"(^|[\^_/\\])(head|berd|hair|uppr|lowr|hand|feet|teef|accs|task|decl|jbib|p_head|p_eyes|p_ears|p_mouth|p_lhand|p_rhand|p_lwrist|p_rwrist|p_hip|p_lfoot|p_rfoot)_(\d{3}|diff_\d{3}|normal_\d{3}|spec_\d{3})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PedFolderRx = new Regex(
            @"(mp_[mf]_freemode_01|_freemode_|\[clothes\]|\[clothing\]|\[eup\]|eup)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly HashSet<string> folderHasMap = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> yftNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Call once with every file that will be processed.</summary>
        public void Index(IEnumerable<string> files)
        {
            foreach (var f in files)
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                var dir = Path.GetDirectoryName(f) ?? "";
                if (ext == ".ymap" || ext == ".ytyp")
                {
                    folderHasMap.Add(GetResourceRoot(dir));
                }
                if (ext == ".yft")
                {
                    var n = Path.GetFileNameWithoutExtension(f);
                    if (n.EndsWith("_hi", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 3);
                    yftNames.Add(n);
                }
            }
        }

        /// <summary>The folder that contains fxmanifest/__resource (or the "stream" parent).</summary>
        public static string GetResourceRoot(string dir)
        {
            var d = dir;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(d); i++)
            {
                if (File.Exists(Path.Combine(d, "fxmanifest.lua")) || File.Exists(Path.Combine(d, "__resource.lua")))
                    return d;
                d = Path.GetDirectoryName(d);
            }
            // fall back to the folder above "stream"
            var idx = dir.IndexOf(Path.DirectorySeparatorChar + "stream", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return dir.Substring(0, idx);
            return dir;
        }

        public AssetCategory Classify(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var dir = Path.GetDirectoryName(path) ?? "";
            var lname = name.ToLowerInvariant();

            if (ext == ".yft")
            {
                if (lname.EndsWith("_hi")) return AssetCategory.VehicleHi;
                if (lname.StartsWith("w_")) return AssetCategory.Weapon;
                return AssetCategory.Vehicle;
            }

            if (ext == ".ydd")
            {
                if (ClothingRx.IsMatch(name) || PedFolderRx.IsMatch(dir)) return AssetCategory.Clothing;
                return AssetCategory.Ped;
            }

            if (ext == ".ytd")
            {
                if (ClothingRx.IsMatch(name)) return AssetCategory.Clothing;
                if (lname.EndsWith("+hi"))
                {
                    var b = name.Substring(0, name.Length - 3);
                    if (yftNames.Contains(b)) return AssetCategory.VehicleHi;
                }
                if (yftNames.Contains(name)) return AssetCategory.Vehicle;
                if (lname.StartsWith("vehicles_") || lname.Contains("livery")) return AssetCategory.Vehicle;
                if (lname.StartsWith("w_")) return AssetCategory.Weapon;
                if (PedFolderRx.IsMatch(dir)) return AssetCategory.Clothing;
                if (folderHasMap.Contains(GetResourceRoot(dir))) return AssetCategory.Map;
                return AssetCategory.Prop;
            }

            if (ext == ".ydr")
            {
                if (lname.StartsWith("w_")) return AssetCategory.Weapon;
                if (ClothingRx.IsMatch(name)) return AssetCategory.Clothing;
                if (folderHasMap.Contains(GetResourceRoot(dir))) return AssetCategory.Map;
                return AssetCategory.Prop;
            }

            if (ext == ".ymap" || ext == ".ytyp" || ext == ".ybn") return AssetCategory.Map;

            return AssetCategory.Unknown;
        }

        public static bool IsNormalMap(string texName)
        {
            var n = (texName ?? "").ToLowerInvariant();
            return n.EndsWith("_n") || n.Contains("_n_") || n.Contains("normal") || n.EndsWith("_nrm") || n.EndsWith("_nm") || n.Contains("bump");
        }

        public static bool IsSpecularMap(string texName)
        {
            var n = (texName ?? "").ToLowerInvariant();
            return n.EndsWith("_s") || n.Contains("_s_") || n.Contains("spec") || n.EndsWith("_sp");
        }

        /// <summary>
        /// Textures that must never be touched:
        ///  - script_rt_* (FiveM: must stay uncompressed)
        ///  - tint palettes / lookup tables / ramps: every row/pixel is a colour entry, compression or
        ///    resizing mixes neighbouring entries and the tints come out wrong
        /// </summary>
        public static bool IsProtectedTexture(string texName)
        {
            var n = (texName ?? "").ToLowerInvariant();
            if (n.StartsWith("script_rt")) return true;
            bool clothingDiffuse = n.Contains("_diff_");
            if (!clothingDiffuse && (n.EndsWith("_pal") || n.Contains("_pal_") || n.Contains("palette") || n.Contains("tint"))) return true;
            if (n.Contains("lookup") || n.EndsWith("_lut") || n.Contains("_lut_") || n.Contains("ramp")) return true;
            return false;
        }

        /// <summary>Strip shaped textures (e.g. 256x8) are almost always palettes / lookup tables.</summary>
        public static bool IsLookupShape(int w, int h)
        {
            return Math.Min(w, h) <= 16 && Math.Max(w, h) >= 64;
        }
    }
}
