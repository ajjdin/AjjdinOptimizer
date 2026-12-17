using System;
using System.IO;
using AjdinOptimizer.Model;
using CodeWalker.GameFiles;

namespace AjdinOptimizer.Util
{
    /// <summary>
    /// Reads the 16 byte RSC7 header of a streamed GTA V resource
    /// (ytd/ydr/ydd/yft/ybn/ymap/ytyp ...) and computes the virtual (system)
    /// and physical (graphics) memory that FiveM reports in its console.
    /// </summary>
    public static class Rsc7
    {
        public const uint Magic = 0x37435352; // "RSC7"

        public static ResourceMemory Read(byte[] data)
        {
            var m = new ResourceMemory { FileSize = data?.Length ?? 0 };
            if (data == null || data.Length < 16) return m;
            uint magic = BitConverter.ToUInt32(data, 0);
            if (magic != Magic) return m;
            m.IsResource = true;
            m.Version = BitConverter.ToInt32(data, 4);
            uint sys = BitConverter.ToUInt32(data, 8);
            uint gfx = BitConverter.ToUInt32(data, 12);
            m.VirtualBytes = RpfResourceFileEntry.GetSizeFromFlags(sys);
            m.PhysicalBytes = RpfResourceFileEntry.GetSizeFromFlags(gfx);
            return m;
        }

        public static ResourceMemory ReadFile(string path)
        {
            // only the header is needed, but FileSize must be the full length
            var fi = new FileInfo(path);
            var m = new ResourceMemory { FileSize = fi.Length };
            if (fi.Length < 16) return m;
            var buf = new byte[16];
            using (var fs = File.OpenRead(path))
            {
                int read = fs.Read(buf, 0, 16);
                if (read < 16) return m;
            }
            var r = Read(buf);
            r.FileSize = fi.Length;
            return r;
        }

        public static string Format(long bytes)
        {
            double mib = bytes / 1048576.0;
            if (mib >= 1.0) return mib.ToString("0.00") + " MiB";
            return (bytes / 1024.0).ToString("0.0") + " KiB";
        }
    }
}
