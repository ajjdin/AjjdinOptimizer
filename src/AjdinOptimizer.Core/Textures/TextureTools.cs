using System;
using System.Collections.Generic;
using CodeWalker.GameFiles;
using CodeWalker.Utils;

namespace AjdinOptimizer.Textures
{
    /// <summary>Format helpers on top of CodeWalker's Texture class.</summary>
    public static class TextureTools
    {
        public static bool IsBlockCompressed(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.D3DFMT_DXT1:
                case TextureFormat.D3DFMT_DXT3:
                case TextureFormat.D3DFMT_DXT5:
                case TextureFormat.D3DFMT_ATI1:
                case TextureFormat.D3DFMT_ATI2:
                case TextureFormat.D3DFMT_BC7:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsUncompressedColor(TextureFormat f)
        {
            return f == TextureFormat.D3DFMT_A8R8G8B8 || f == TextureFormat.D3DFMT_X8R8G8B8 || f == TextureFormat.D3DFMT_A8B8G8R8;
        }

        public static BcFormat? ToBc(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.D3DFMT_DXT1: return BcFormat.BC1;
                case TextureFormat.D3DFMT_DXT3: return BcFormat.BC2;
                case TextureFormat.D3DFMT_DXT5: return BcFormat.BC3;
                case TextureFormat.D3DFMT_ATI1: return BcFormat.BC4;
                case TextureFormat.D3DFMT_ATI2: return BcFormat.BC5;
                default: return null;
            }
        }

        /// <summary>Can we produce this format ourselves (without texconv)?</summary>
        public static bool CanEncode(TextureFormat f)
        {
            return ToBc(f).HasValue || f == TextureFormat.D3DFMT_A8R8G8B8 || f == TextureFormat.D3DFMT_X8R8G8B8 ||
                   f == TextureFormat.D3DFMT_A8B8G8R8 || f == TextureFormat.D3DFMT_L8 || f == TextureFormat.D3DFMT_A8;
        }

        /// <summary>Can CodeWalker decode this format to pixels? (BC7 decode is not implemented in CodeWalker)</summary>
        public static bool CanDecode(TextureFormat f)
        {
            return f != TextureFormat.D3DFMT_BC7;
        }

        public static string FormatName(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.D3DFMT_DXT1: return "DXT1";
                case TextureFormat.D3DFMT_DXT3: return "DXT3";
                case TextureFormat.D3DFMT_DXT5: return "DXT5";
                case TextureFormat.D3DFMT_ATI1: return "ATI1";
                case TextureFormat.D3DFMT_ATI2: return "ATI2";
                case TextureFormat.D3DFMT_BC7: return "BC7";
                case TextureFormat.D3DFMT_A8R8G8B8: return "A8R8G8B8";
                case TextureFormat.D3DFMT_X8R8G8B8: return "X8R8G8B8";
                case TextureFormat.D3DFMT_A8B8G8R8: return "A8B8G8R8";
                case TextureFormat.D3DFMT_A1R5G5B5: return "A1R5G5B5";
                case TextureFormat.D3DFMT_A8: return "A8";
                case TextureFormat.D3DFMT_L8: return "L8";
                default: return f.ToString();
            }
        }

        /// <summary>Byte size of one mip level (same rules as DirectXTex / CodeWalker).</summary>
        public static int LevelSize(TextureFormat f, int w, int h)
        {
            var dxgi = DDSIO.GetDXGIFormat(f);
            DDSIO.DXTex.ComputePitch(dxgi, Math.Max(1, w), Math.Max(1, h), out int row, out int slice, 0);
            return slice;
        }

        public static int ChainSize(TextureFormat f, int w, int h, int levels)
        {
            int total = 0;
            for (int l = 0; l < levels; l++)
            {
                total += LevelSize(f, Math.Max(1, w >> l), Math.Max(1, h >> l));
            }
            return total;
        }

        /// <summary>Stride exactly as CodeWalker computes it when importing a DDS.</summary>
        public static ushort ComputeStride(TextureFormat f, int w, int h)
        {
            int slice = LevelSize(f, w, h);
            return (ushort)Math.Max(1, slice / Math.Max(1, h));
        }

        public static long DataBytes(Texture t) => t?.Data?.FullData?.LongLength ?? 0;

        public static string Describe(Texture t)
        {
            if (t == null) return "";
            return $"{t.Width}x{t.Height} {FormatName(t.Format)} mips:{t.Levels}";
        }

        /// <summary>Removes the k biggest mip levels (lossless downscale by 2^k, re-uses existing mips).</summary>
        public static bool TryDropTopMips(Texture t, int k)
        {
            if (t?.Data?.FullData == null || k <= 0) return false;
            if (t.Levels <= k) return false;
            int w = t.Width, h = t.Height;
            int offset = 0;
            for (int l = 0; l < k; l++) offset += LevelSize(t.Format, Math.Max(1, w >> l), Math.Max(1, h >> l));
            int nw = Math.Max(1, w >> k), nh = Math.Max(1, h >> k);
            int newLevels = t.Levels - k;
            int remaining = ChainSize(t.Format, nw, nh, newLevels);
            if (offset + remaining > t.Data.FullData.Length) return false; // truncated / unexpected layout
            var nd = new byte[remaining];
            Buffer.BlockCopy(t.Data.FullData, offset, nd, 0, remaining);
            t.Data.FullData = nd;
            t.Width = (ushort)nw;
            t.Height = (ushort)nh;
            t.Levels = (byte)newLevels;
            t.Stride = ComputeStride(t.Format, nw, nh);
            return true;
        }

        /// <summary>Checks that the data really holds the declared mip chain.</summary>
        public static bool HasValidChain(Texture t)
        {
            if (t?.Data?.FullData == null) return false;
            int need = ChainSize(t.Format, t.Width, t.Height, Math.Max(1, (int)t.Levels));
            return t.Data.FullData.Length >= need;
        }

        /// <summary>Encodes a full chain of BGRA levels into the target format.</summary>
        public static byte[] EncodeChain(List<(byte[] px, int w, int h)> levels, TextureFormat fmt)
        {
            var parts = new List<byte[]>();
            int total = 0;
            var bc = ToBc(fmt);
            foreach (var lv in levels)
            {
                byte[] enc;
                if (bc.HasValue)
                {
                    enc = BcEncoder.Compress(lv.px, lv.w, lv.h, bc.Value);
                }
                else
                {
                    enc = PackUncompressed(lv.px, lv.w, lv.h, fmt);
                }
                parts.Add(enc);
                total += enc.Length;
            }
            var all = new byte[total];
            int o = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, all, o, p.Length); o += p.Length; }
            return all;
        }

        private static byte[] PackUncompressed(byte[] bgra, int w, int h, TextureFormat fmt)
        {
            int n = w * h;
            switch (fmt)
            {
                case TextureFormat.D3DFMT_A8R8G8B8: // memory order B,G,R,A
                    return (byte[])bgra.Clone();
                case TextureFormat.D3DFMT_X8R8G8B8:
                    {
                        var r = (byte[])bgra.Clone();
                        for (int i = 3; i < r.Length; i += 4) r[i] = 255;
                        return r;
                    }
                case TextureFormat.D3DFMT_A8B8G8R8: // memory order R,G,B,A
                    {
                        var r = new byte[n * 4];
                        for (int i = 0; i < n; i++)
                        {
                            r[i * 4 + 0] = bgra[i * 4 + 2];
                            r[i * 4 + 1] = bgra[i * 4 + 1];
                            r[i * 4 + 2] = bgra[i * 4 + 0];
                            r[i * 4 + 3] = bgra[i * 4 + 3];
                        }
                        return r;
                    }
                case TextureFormat.D3DFMT_L8:
                    {
                        var r = new byte[n];
                        for (int i = 0; i < n; i++) r[i] = bgra[i * 4 + 2];
                        return r;
                    }
                case TextureFormat.D3DFMT_A8:
                    {
                        var r = new byte[n];
                        for (int i = 0; i < n; i++) r[i] = bgra[i * 4 + 3];
                        return r;
                    }
                default:
                    throw new NotSupportedException("Cannot pack " + fmt);
            }
        }
    }
}
