using System;
using System.IO;
using System.IO.Compression;

namespace AjdinOptimizer.Util
{
    /// <summary>Minimal PNG writer (RGBA8) for preview images - no System.Drawing needed.</summary>
    public static class Png
    {
        private static readonly uint[] Crc = BuildCrc();

        private static uint[] BuildCrc()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }

        private static uint CrcOf(byte[] type, byte[] data)
        {
            uint c = 0xFFFFFFFFu;
            foreach (var b in type) c = Crc[(c ^ b) & 0xFF] ^ (c >> 8);
            foreach (var b in data) c = Crc[(c ^ b) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }

        private static void WriteBE(Stream s, uint v)
        {
            s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
        }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            var t = System.Text.Encoding.ASCII.GetBytes(type);
            WriteBE(s, (uint)data.Length);
            s.Write(t, 0, 4);
            s.Write(data, 0, data.Length);
            WriteBE(s, CrcOf(t, data));
        }

        public static byte[] EncodeBgra(byte[] bgra, int w, int h)
        {
            var raw = new byte[(w * 4 + 1) * h];
            for (int y = 0; y < h; y++)
            {
                int o = y * (w * 4 + 1);
                raw[o] = 0;
                for (int x = 0; x < w; x++)
                {
                    int si = (y * w + x) * 4, di = o + 1 + x * 4;
                    raw[di] = bgra[si + 2]; raw[di + 1] = bgra[si + 1]; raw[di + 2] = bgra[si]; raw[di + 3] = bgra[si + 3];
                }
            }
            byte[] z;
            using (var ms = new MemoryStream())
            {
                using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, true)) zs.Write(raw, 0, raw.Length);
                z = ms.ToArray();
            }
            using (var outp = new MemoryStream())
            {
                outp.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
                var ihdr = new byte[13];
                ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16); ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
                ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16); ihdr[6] = (byte)(h >> 8); ihdr[7] = (byte)h;
                ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
                Chunk(outp, "IHDR", ihdr);
                Chunk(outp, "IDAT", z);
                Chunk(outp, "IEND", Array.Empty<byte>());
                return outp.ToArray();
            }
        }

        public static void WriteBgra(string path, byte[] bgra, int w, int h)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            File.WriteAllBytes(path, EncodeBgra(bgra, w, h));
        }
    }
}
