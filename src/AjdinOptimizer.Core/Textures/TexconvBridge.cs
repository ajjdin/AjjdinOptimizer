using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using CodeWalker.GameFiles;
using CodeWalker.Utils;

namespace AjdinOptimizer.Textures
{
    /// <summary>
    /// Optional bridge to Microsoft's texconv.exe (DirectXTex, MIT licence).
    /// When present it is used for re-encoding: better BC quality, BC7 support, GPU acceleration.
    /// Download: https://github.com/microsoft/DirectXTex/releases  (put texconv.exe into the tools folder)
    /// </summary>
    public class TexconvBridge
    {
        public string ExePath { get; private set; }
        public bool Available => !string.IsNullOrEmpty(ExePath) && File.Exists(ExePath);

        public static TexconvBridge Find(string configuredPath)
        {
            var b = new TexconvBridge();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return b;
            var candidates = new[]
            {
                configuredPath,
                Path.Combine(AppContext.BaseDirectory, "tools", "texconv.exe"),
                Path.Combine(AppContext.BaseDirectory, "texconv.exe"),
                Path.Combine(Environment.CurrentDirectory, "tools", "texconv.exe"),
            };
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) { b.ExePath = Path.GetFullPath(c); break; }
            }
            return b;
        }

        private static string TexconvFormat(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.D3DFMT_DXT1: return "BC1_UNORM";
                case TextureFormat.D3DFMT_DXT3: return "BC2_UNORM";
                case TextureFormat.D3DFMT_DXT5: return "BC3_UNORM";
                case TextureFormat.D3DFMT_ATI1: return "BC4_UNORM";
                case TextureFormat.D3DFMT_ATI2: return "BC5_UNORM";
                case TextureFormat.D3DFMT_BC7: return "BC7_UNORM";
                case TextureFormat.D3DFMT_A8R8G8B8: return "B8G8R8A8_UNORM";
                case TextureFormat.D3DFMT_X8R8G8B8: return "B8G8R8X8_UNORM";
                case TextureFormat.D3DFMT_A8B8G8R8: return "R8G8B8A8_UNORM";
                case TextureFormat.D3DFMT_L8: return "R8_UNORM";
                case TextureFormat.D3DFMT_A8: return "A8_UNORM";
                default: return null;
            }
        }

        /// <summary>
        /// Converts the texture in place. Returns false (texture untouched) on any problem,
        /// so the caller can fall back to the built-in encoder.
        /// </summary>
        public bool TryConvert(Texture tex, int w, int h, TextureFormat fmt, int mipLevels, bool keepCoverage, out string error)
        {
            error = null;
            if (!Available) { error = "texconv not found"; return false; }
            var fmtName = TexconvFormat(fmt);
            if (fmtName == null) { error = "format not supported by texconv bridge"; return false; }
            if (TextureTools.IsBlockCompressed(fmt) && ((w % 4) != 0 || (h % 4) != 0)) { error = "size not multiple of 4"; return false; }

            string dir = Path.Combine(Path.GetTempPath(), "ajdinopt_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                string outDir = Path.Combine(dir, "out");
                Directory.CreateDirectory(outDir);
                string input = Path.Combine(dir, "tex.dds");
                File.WriteAllBytes(input, DDSIO.GetDDSFile(tex));

                var psi = new ProcessStartInfo
                {
                    FileName = ExePath,
                    Arguments = $"-nologo -y -w {w} -h {h} -m {mipLevels} -f {fmtName} -if FANT{(keepCoverage && mipLevels > 1 ? " --keep-coverage 0.5" : "")} -o \"{outDir}\" \"{input}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (var p = Process.Start(psi))
                {
                    string so = p.StandardOutput.ReadToEnd();
                    string se = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } error = "texconv timeout"; return false; }
                    if (p.ExitCode != 0) { error = "texconv exit " + p.ExitCode + ": " + (se + so).Trim(); return false; }
                }
                string output = Path.Combine(outDir, "tex.dds");
                if (!File.Exists(output)) { error = "texconv produced no output"; return false; }
                var nt = DDSIO.GetTexture(File.ReadAllBytes(output));
                if (nt?.Data?.FullData == null) { error = "could not read texconv output"; return false; }
                if (nt.Format != fmt) { error = "texconv returned " + nt.Format; return false; }

                tex.Width = nt.Width;
                tex.Height = nt.Height;
                tex.Levels = nt.Levels;
                tex.Format = nt.Format;
                tex.Stride = nt.Stride;
                tex.Data.FullData = nt.Data.FullData;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
