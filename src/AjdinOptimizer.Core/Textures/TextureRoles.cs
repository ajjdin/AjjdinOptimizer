using System;
using System.Collections.Concurrent;
using AjdinOptimizer.Util;
using CodeWalker.GameFiles;

namespace AjdinOptimizer.Textures
{
    /// <summary>What a texture is used for, read from the shaders that use it.</summary>
    public enum TextureRole
    {
        Unknown,
        Diffuse,
        Normal,
        Specular,
        Detail,
        Dirt,
        Environment,
        Palette,   // TintPaletteSampler - never touch
        Lookup     // font atlases, LUTs, distance maps, plate backgrounds - never touch
    }

    /// <summary>
    /// Texture name -> role, collected from every ydr/ydd/yft shader of the resources.
    /// A texture is matched by name (the same way the game links shader parameters to texture dictionaries).
    /// </summary>
    public class TextureRoleMap
    {
        private readonly ConcurrentDictionary<string, TextureRole> roles = new ConcurrentDictionary<string, TextureRole>(StringComparer.OrdinalIgnoreCase);

        public int Count => roles.Count;

        public static TextureRole RoleFromSampler(uint samplerHash)
        {
            var name = ((ShaderParamNames)samplerHash).ToString();
            if (uint.TryParse(name, out _)) return TextureRole.Unknown; // hash not in CodeWalker's list
            var n = name.ToLowerInvariant();
            if (n == "tintpalettesampler" || n.Contains("palette")) return TextureRole.Palette;
            if (n == "lookupsampler" || n == "fontsampler" || n == "distancemapsampler" || n == "platebgsampler" || n.Contains("lookup")) return TextureRole.Lookup;
            if (n.Contains("bump") || n.Contains("normal")) return TextureRole.Normal;
            if (n.Contains("spec")) return TextureRole.Specular;
            if (n.Contains("dirt")) return TextureRole.Dirt;
            if (n.Contains("detail")) return TextureRole.Detail;
            if (n.Contains("environment") || n.Contains("reflection") || n.Contains("snow")) return TextureRole.Environment;
            if (n.Contains("diffuse") || n == "texturesampler") return TextureRole.Diffuse;
            return TextureRole.Unknown;
        }

        /// <summary>Higher number wins when one texture is used in two different slots.</summary>
        private static int Priority(TextureRole r)
        {
            switch (r)
            {
                case TextureRole.Palette: return 100;
                case TextureRole.Lookup: return 90;
                case TextureRole.Normal: return 50;
                case TextureRole.Diffuse: return 40;   // a texture used as diffuse anywhere must keep full quality
                case TextureRole.Environment: return 30;
                case TextureRole.Detail: return 20;
                case TextureRole.Specular: return 15;
                case TextureRole.Dirt: return 10;
                default: return 0;
            }
        }

        public void Set(string texName, TextureRole role)
        {
            if (string.IsNullOrEmpty(texName) || role == TextureRole.Unknown) return;
            roles.AddOrUpdate(texName, role, (k, old) => Priority(role) > Priority(old) ? role : old);
        }

        /// <summary>Reads every texture parameter of every shader of the drawable.</summary>
        public void Register(DrawableBase d)
        {
            var shaders = d?.ShaderGroup?.Shaders?.data_items;
            if (shaders == null) return;
            foreach (var sh in shaders)
            {
                var pl = sh?.ParametersList;
                if (pl?.Parameters == null || pl.Hashes == null) continue;
                int n = Math.Min(pl.Parameters.Length, pl.Hashes.Length);
                for (int i = 0; i < n; i++)
                {
                    var p = pl.Parameters[i];
                    if (p == null || p.DataType != 0) continue;
                    var tb = p.Data as TextureBase;
                    if (tb == null || string.IsNullOrEmpty(tb.Name)) continue;
                    Set(tb.Name, RoleFromSampler((uint)pl.Hashes[i]));
                }
            }
        }

        /// <summary>Role from the shaders if known, otherwise from the GTA naming conventions.</summary>
        public TextureRole Get(string texName)
        {
            if (!string.IsNullOrEmpty(texName) && roles.TryGetValue(texName, out var r)) return r;
            return FromName(texName);
        }

        public static TextureRole FromName(string texName)
        {
            var n = (texName ?? "").ToLowerInvariant();
            if (AssetClassifier.IsProtectedTexture(n)) return n.StartsWith("script_rt") ? TextureRole.Lookup : TextureRole.Palette;
            if (n.Contains("_normal_") || AssetClassifier.IsNormalMap(n)) return TextureRole.Normal;
            if (n.Contains("_spec_") || AssetClassifier.IsSpecularMap(n)) return TextureRole.Specular;
            if (n.Contains("_diff_")) return TextureRole.Diffuse;
            if (n.Contains("dirt")) return TextureRole.Dirt;
            return TextureRole.Unknown;
        }
    }
}
