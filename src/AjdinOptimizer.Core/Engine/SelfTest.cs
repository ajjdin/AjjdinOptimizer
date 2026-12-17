using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using AjdinOptimizer.Geometry;
using AjdinOptimizer.Model;
using AjdinOptimizer.Settings;
using AjdinOptimizer.Textures;
using CodeWalker.GameFiles;
using CodeWalker.Utils;

namespace AjdinOptimizer.Engine
{
    /// <summary>
    /// Builds real GTA V resources (ytd, ydr, ymap, ytyp, lua) with known problems,
    /// runs the optimizer on them and checks the results. Run it after building
    /// to make sure everything works on your machine: AjdinOptimizer.Cli selftest
    /// </summary>
    public static class SelfTest
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static byte[] opaqueDxt5Before, solidBefore;

        public static bool Run(Action<string> log, string workDir = null)
        {
            workDir ??= Path.Combine(Path.GetTempPath(), "ajdinopt_selftest_" + DateTime.Now.ToString("HHmmss"));
            var resources = Path.Combine(workDir, "resources");
            var res = Path.Combine(resources, "ajdin_test_res");
            var stream = Path.Combine(res, "stream");
            Directory.CreateDirectory(stream);
            Directory.CreateDirectory(Path.Combine(res, "client"));
            int fails = 0;
            void Check(bool ok, string what)
            {
                log((ok ? "  [OK]   " : "  [FAIL] ") + what);
                if (!ok) fails++;
            }

            log("== Self-test: generišem testne fajlove u " + workDir);

            // ---------------- BC encoder quality ----------------
            {
                var img = Pattern(256, 256, alpha: false);
                foreach (var f in new[] { TextureFormat.D3DFMT_DXT1, TextureFormat.D3DFMT_DXT5 })
                {
                    var t = MakeTexture("q", 256, 256, f, img, mips: false);
                    var back = DDSIO.GetPixels(t, 0);
                    double psnr = Psnr(img, back);
                    Check(psnr > 28, $"BC enkoder {TextureTools.FormatName(f)} kvalitet PSNR {psnr:0.0} dB");
                }
            }

            // ---------------- YTD ----------------
            {
                var td = new TextureDictionary();
                var list = new List<Texture>
                {
                    MakeTexture("big_diffuse", 4096, 4096, TextureFormat.D3DFMT_DXT1, Noise(4096, 4096, 1, false), mips: true),
                    MakeTexture("raw_opaque", 1024, 1024, TextureFormat.D3DFMT_A8R8G8B8, Pattern(1024, 1024, false), mips: false),
                    MakeTexture("raw_alpha", 1000, 600, TextureFormat.D3DFMT_A8R8G8B8, WithAlphaGradient(Fabric(1000, 600), 1000, 600), mips: false),
                    MakeTexture("solid_spec", 2048, 2048, TextureFormat.D3DFMT_DXT1, Solid(2048, 2048, 40, 90, 200), mips: true),
                    MakeTexture("opaque_dxt5", 1024, 1024, TextureFormat.D3DFMT_DXT5, Noise(1024, 1024, 3, false), mips: true),
                    MakeTexture("upscaled_2048", 2048, 2048, TextureFormat.D3DFMT_DXT1, ImageOps.Resize(Natural(512, 512, 4), 512, 512, 2048, 2048), mips: true),
                    MakeTexture("detail_2048", 2048, 2048, TextureFormat.D3DFMT_DXT1, Natural(2048, 2048, 5), mips: true),
                    MakeTexture("test_n", 1024, 1024, TextureFormat.D3DFMT_A8R8G8B8, NormalMap(1024, 1024), mips: false),
                    MakeTexture("noise_raw", 512, 512, TextureFormat.D3DFMT_A8R8G8B8, Noise(512, 512, 7, false), mips: false),
                    MakeTexture("ajdin_colors", 128, 32, TextureFormat.D3DFMT_A8R8G8B8, Noise(128, 32, 6, false), mips: false),
                    MakeTexture("script_rt_dials", 256, 128, TextureFormat.D3DFMT_A8R8G8B8, Pattern(256, 128, false), mips: false),
                    MakeTexture("prop_bench_pal", 256, 8, TextureFormat.D3DFMT_A8R8G8B8, Pattern(256, 8, false), mips: false),
                    MakeTexture("lace_cutout", 512, 512, TextureFormat.D3DFMT_A8R8G8B8, Cutout(512, 512), mips: false),
                };
                opaqueDxt5Before = DDSIO.GetPixels(list.First(x => x.Name == "opaque_dxt5"), 0);
                solidBefore = DDSIO.GetPixels(list.First(x => x.Name == "solid_spec"), 0);
                td.BuildFromTextureList(list);
                var ytd = new YtdFile { TextureDict = td };
                File.WriteAllBytes(Path.Combine(stream, "ajdin_test_prop.ytd"), ytd.Save());
            }

            // ---------------- YDR (sphere 40k tris, UV seam) ----------------
            {
                var xml = SphereDrawableXml("ajdin_test_prop", 160, 128, 2.0f);
                var doc = new XmlDocument(); doc.LoadXml(xml);
                var bytes = XmlMeta.GetData(doc, MetaFormat.Ydr, "");
                File.WriteAllBytes(Path.Combine(stream, "ajdin_test_prop.ydr"), bytes);
            }

            // ---------------- YTYP + YMAP ----------------
            {
                var doc = new XmlDocument(); doc.LoadXml(YtypXml());
                File.WriteAllBytes(Path.Combine(stream, "ajdin_test_types.ytyp"), XmlMeta.GetData(doc, MetaFormat.RSC, ""));
                var doc2 = new XmlDocument(); doc2.LoadXml(YmapXml());
                File.WriteAllBytes(Path.Combine(stream, "ajdin_test_map.ymap"), XmlMeta.GetData(doc2, MetaFormat.RSC, ""));
            }

            // ---------------- scripts ----------------
            File.WriteAllText(Path.Combine(res, "fxmanifest.lua"), "fx_version 'adamant'\ngame 'gta5'\nclient_script 'client/main.lua'\nthis_is_a_map 'yes'\n");
            File.WriteAllText(Path.Combine(res, "client", "main.lua"),
                "Citizen.CreateThread(function()\n  while true do\n    Citizen.Wait(0)\n    local ped = GetPlayerPed(-1)\n    local c = GetEntityCoords(ped)\n    if GetDistanceBetweenCoords(c, 0.0, 0.0, 0.0, true) < 5.0 then\n      DrawMarker(1, 0.0, 0.0, 0.0, 0,0,0, 0,0,0, 1.0,1.0,1.0, 255,0,0,100, false,false,2,false,nil,nil,false)\n    end\n  end\nend)\n\nCreateThread(function()\n  while true do\n    local x = 1\n  end\nend)\n");

            Directory.CreateDirectory(Path.Combine(res, "data"));
            File.WriteAllText(Path.Combine(res, "data", "vehicles.meta"),
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<CVehicleModelInfo__InitDataList>\n  <InitDatas>\n    <Item>\n      <modelName>ajdincar</modelName>\n      <lodDistances content=\"float_array\">\n        150.000000\n        300.000000\n        500.000000\n        750.000000\n        2000.000000\n      </lodDistances>\n    </Item>\n  </InitDatas>\n</CVehicleModelInfo__InitDataList>\n");

            // ---------------- run ----------------
            var settings = OptimizerSettings.FromPreset(OptimizerPreset.Balanced);
            settings.UseTexconv = false; // test the built-in path
            var engine = new OptimizerEngine(settings);
            engine.Log += m => log("    " + m);
            var outDir = Path.Combine(workDir, "out");
            BuildClothingResource(Path.Combine(resources, "ajdin_clothes"), log);
            BuildCarResources(resources);
            var report = engine.Run(resources, outDir);

            log("== Provjera rezultata");
            var ostream = Path.Combine(outDir, "ajdin_test_res", "stream");

            // ytd
            try
            {
                var y = new YtdFile(); y.Load(File.ReadAllBytes(Path.Combine(ostream, "ajdin_test_prop.ytd")));
                var d = y.TextureDict.Textures.data_items.ToDictionary(t => t.Name, t => t);
                var big = d["big_diffuse"];
                Check(big.Width == 2048 && big.Height == 2048 && big.Format == TextureFormat.D3DFMT_DXT1, "4096 DXT1 -> " + TextureTools.Describe(big));
                var ro = d["raw_opaque"];
                Check(ro.Format == TextureFormat.D3DFMT_DXT1 && ro.Levels > 1, "A8R8G8B8 bez alfe -> " + TextureTools.Describe(ro));
                var ra = d["raw_alpha"];
                Check(ra.Format == TextureFormat.D3DFMT_DXT5 && ra.Width == 1024 && ra.Height == 512, "1000x600 A8R8G8B8 sa alfom -> " + TextureTools.Describe(ra));
                var rt = d["script_rt_dials"];
                Check(rt.Format == TextureFormat.D3DFMT_A8R8G8B8 && rt.Width == 256, "script_rt netaknut -> " + TextureTools.Describe(rt));
                var sol = d["solid_spec"];
                var solPx = DDSIO.GetPixels(sol, 0);
                Check(sol.Width == 4 && sol.Height == 4 && solPx[0] == solidBefore[0] && solPx[1] == solidBefore[1] && solPx[2] == solidBefore[2], "jednobojna 2048 -> " + TextureTools.Describe(sol) + " (ista boja)");
                var o5 = d["opaque_dxt5"];
                var o5px = DDSIO.GetPixels(o5, 0);
                int diff = 0; for (int i = 0; i < o5px.Length; i++) diff = Math.Max(diff, Math.Abs(o5px[i] - opaqueDxt5Before[i]));
                Check(o5.Format == TextureFormat.D3DFMT_DXT1 && o5.Width == 1024 && diff == 0, $"DXT5 bez alfe -> {TextureTools.Describe(o5)}, razlika u pikselima: {diff}");
                var up = d["upscaled_2048"];
                Check(up.Width <= 1024, "lažni 2048 (razvučen iz 256) -> " + TextureTools.Describe(up));
                var det = d["detail_2048"];
                Check(det.Width == 2048 && det.Height == 2048, "pravi detalj 2048 ostaje -> " + TextureTools.Describe(det));
                var nm = d["test_n"];
                var nmMip = DDSIO.GetPixels(nm, Math.Min(4, nm.Levels - 1));
                double nl = 0; int nn = 0;
                for (int i = 0; i < nmMip.Length; i += 4) { double vx = nmMip[i + 2] / 127.5 - 1, vy = nmMip[i + 1] / 127.5 - 1, vz = nmMip[i] / 127.5 - 1; nl += Math.Sqrt(vx * vx + vy * vy + vz * vz); nn++; }
                Check(nm.Levels > 4 && nl / nn > 0.95, $"normal mapa (prepoznata preko shadera) mipmape normalizovane: dužina {nl / nn:0.000}");
                var nr = d["noise_raw"];
                Check(nr.Format == TextureFormat.D3DFMT_A8R8G8B8 && nr.Width == 512, "kontrola kvalitete: šum koji DXT ne može prenijeti ostaje original -> " + TextureTools.Describe(nr));
                var col = d["ajdin_colors"];
                Check(col.Format == TextureFormat.D3DFMT_A8R8G8B8 && col.Width == 128 && col.Height == 32, "paleta prepoznata preko shadera (TintPaletteSampler) netaknuta -> " + TextureTools.Describe(col));
                var pal = d["prop_bench_pal"];
                Check(pal.Format == TextureFormat.D3DFMT_A8R8G8B8 && pal.Width == 256 && pal.Height == 8, "tint paleta netaknuta -> " + TextureTools.Describe(pal));
                var lace = d["lace_cutout"];
                double c0 = ImageOps.Coverage(DDSIO.GetPixels(lace, 0), 1.0, 128);
                int mipFar = Math.Min(lace.Levels - 1, 4);
                double cFar = ImageOps.Coverage(DDSIO.GetPixels(lace, mipFar), 1.0, 128);
                Check(lace.Levels > 4 && cFar > c0 * 0.6 && cFar < c0 * 1.6, $"cutout alpha (čipka) na daljinu: vidljivo {c0 * 100:0}% -> mip {mipFar}: {cFar * 100:0}%");
                var px = DDSIO.GetPixels(ra, 0);
                Check(px != null && px.Length == 1024 * 512 * 4, "nova tekstura se dekodira");
                var fr = report.Files.First(f => f.RelativePath.EndsWith("ajdin_test_prop.ytd"));
                Check(fr.After.PhysicalBytes < fr.Before.PhysicalBytes, $"YTD fizička memorija {fr.Before.PhysicalMiB:0.00} -> {fr.After.PhysicalMiB:0.00} MiB");
            }
            catch (Exception ex) { Check(false, "YTD: " + ex.Message); }

            // ydr
            try
            {
                var y = new YdrFile(); y.Load(File.ReadAllBytes(Path.Combine(ostream, "ajdin_test_prop.ydr")));
                var st = DrawableOptimizer.GetStats(y.Drawable);
                Check(st.Med > 0 && st.Low > 0 && st.VLow > 0, $"LOD-ovi generisani: H {st.High:N0} / M {st.Med:N0} / L {st.Low:N0} / VL {st.VLow:N0}");
                Check(st.High > st.Med && st.Med > st.Low && st.Low > st.VLow, "LOD-ovi su sve lakši");
                Check(y.Drawable.LodDistHigh < y.Drawable.LodDistMed && y.Drawable.LodDistMed < y.Drawable.LodDistLow, $"LOD distance {y.Drawable.LodDistHigh:0}/{y.Drawable.LodDistMed:0}/{y.Drawable.LodDistLow:0}/{y.Drawable.LodDistVlow:0}");
                // geometry sanity: every index inside the vertex buffer
                bool ok = true;
                foreach (var m in y.Drawable.AllModels)
                    foreach (var g in m.Geometries)
                        if (g.IndexBuffer.Indices.Any(i => i >= g.VertexData.VertexCount)) ok = false;
                Check(ok, "svi indeksi validni u novim LOD-ovima");
            }
            catch (Exception ex) { Check(false, "YDR: " + ex.Message); }

            // ytyp / ymap
            try
            {
                var t = new YtypFile(); t.Load(File.ReadAllBytes(Path.Combine(ostream, "ajdin_test_types.ytyp")));
                var a = t.AllArchetypes.First();
                Check(a._BaseArchetypeDef.lodDist <= 150.1f, $"archetype lodDist 1000 -> {a._BaseArchetypeDef.lodDist:0}");
                var m = new YmapFile(); m.Load(File.ReadAllBytes(Path.Combine(ostream, "ajdin_test_map.ymap")));
                Check(m.AllEntities.Length == 3, $"duplikati uklonjeni: 5 -> {m.AllEntities.Length} entiteta");
                var ext = m.CMapData.streamingExtentsMax - m.CMapData.streamingExtentsMin;
                Check(ext.X < 2000, $"streaming extents popravljeni: 10000 m -> {ext.X:0} m");
            }
            catch (Exception ex) { Check(false, "YMAP/YTYP: " + ex.Message); }

            // scripts
            var codes = report.GlobalIssues.Select(i => i.Code).ToList();
            Check(codes.Contains("LUA_LOOP_NO_WAIT"), "Lua: petlja bez Wait pronađena");
            Check(codes.Contains("LUA_WAIT0_HEAVY"), "Lua: Wait(0) sa skupim nativima pronađen");
            Check(codes.Contains("LUA_DISTANCE_NATIVE") && codes.Contains("LUA_GETPLAYERPED"), "Lua: GetDistanceBetweenCoords / GetPlayerPed(-1)");
            Check(codes.Contains("MANIFEST_LUA54") && codes.Contains("MANIFEST_FXVERSION"), "fxmanifest provjere");
            Check(codes.Contains("VEH_LODDIST_L0") && codes.Contains("VEH_LODDIST_MAX"), "vehicles.meta lodDistances provjera");

            // ---------------- error finder: clothing ----------------
            var all = report.GlobalIssues;
            bool Has(string code, string text) => all.Any(i => i.Code == code && i.Message.Contains(text));
            Check(Has("CLOTH_LEGS_NO_SKIN", "lowr_000"), "odjeća: šorc (gole noge) kao _u -> prepoznat (treba 'Has skin')");
            Check(!all.Any(i => i.Message.StartsWith("lowr_001") && i.Code.StartsWith("CLOTH_LEGS")), "odjeća: trenerka (pokrivene noge) -> nema lažne prijave");
            Check(!all.Any(i => i.Message.StartsWith("lowr_004") && i.Code == "CLOTH_LEGS_NO_SKIN"), "odjeća: bež hlače (boja slična koži) -> nisu proglašene golim nogama");
            Check(Has("CLOTH_R_WITH_UNI", "lowr_002"), "odjeća: _r model sa _uni teksturom -> kritično");
            Check(Has("CLOTH_LETTER_GAP", "lowr_003"), "odjeća: fali slovo teksture (a, c bez b)");
            var legImg = all.FirstOrDefault(i => i.Code == "CLOTH_LEGS_NO_SKIN")?.ImagePath;
            Check(legImg != null && File.Exists(legImg), "odjeća: slika sa označenim nogama napravljena");
            if (ymtBuilt)
            {
                Check(Has("CLOTH_YMT_MISMATCH", "lowr_002") || Has("CLOTH_YMT_TEX_MISMATCH", "lowr_002") || Has("CLOTH_YMT_MISMATCH", "lowr_000"), "odjeća: .ymt propMask ne odgovara fajlovima");
                Check(Has("CLOTH_YMT_MISSING_FILE", "lowr_005"), "odjeća: .ymt traži model koji ne postoji");
            }
            else log("  [--]   .ymt test preskočen (testni .ymt nije napravljen)");

            // ---------------- error finder: vehicles ----------------
            Check(all.Any(i => i.Code == "VEH_NO_MODEL" && i.Message.Contains("ajdinghost")), "auta: vehicles.meta model bez .yft -> neće se spawnati");
            Check(all.Any(i => i.Code == "VEH_MODKIT_CONFLICT" && i.Message.Contains("777")), "auta: isti modkit ID u dva resursa -> tuning se miješa");
            Check(all.Any(i => i.Code == "VEH_KIT_MISSING"), "auta: carvariations koristi nepostojeći kit");
            Check(all.Any(i => i.Code == "VEH_DATAFILE_MISSING" && i.File.Contains("ajdin_cars2")), "auta: meta bez data_file u fxmanifest");

            // ---------------- heat map ----------------
            Check(report.HeatMapPath != null && File.Exists(report.HeatMapPath) && File.ReadAllText(report.HeatMapPath).Contains("ajdin_test_res"), "mapa opterećenja napravljena (" + (report.HeatMapPath ?? "-") + ")");

            // ---------------- before / after ----------------
            try
            {
                var changes = Report.PreviewService.GetChanges(report);
                var ch = changes.FirstOrDefault(c => c.Change.Name == "big_diffuse");
                var a = Report.PreviewService.Load(ch.OriginalFile, ch.Change.Name);
                var b = Report.PreviewService.Load(ch.OptimizedFile, ch.Change.Name);
                var diff = Report.PreviewService.Diff(a, b, out double dpsnr);
                Check(a.Bgra != null && b.Bgra != null && diff != null && a.Width == 4096 && b.Width == 2048, $"prije/poslije: original {a.Width} vs optimizovano {b.Width}, razlika {dpsnr:0.0} dB");
                bool ok = Report.PreviewService.RevertTexture(ch, out string rerr);
                var back = Report.PreviewService.Load(ch.OptimizedFile, ch.Change.Name);
                Check(ok && back.Width == 4096, "vrati original (jedna tekstura) radi" + (rerr != null ? ": " + rerr : ""));
            }
            catch (Exception ex) { Check(false, "prije/poslije: " + ex.Message); }

            log(fails == 0 ? "== SELF-TEST PROŠAO ✔" : $"== SELF-TEST: {fails} provjera nije prošlo ✘");
            return fails == 0;
        }

        // ------------------------------------------------------------------

        private static bool ymtBuilt;

        private static void Ytd1(string path, string texName, byte[] px, int w, int h)
        {
            var td = new TextureDictionary();
            td.BuildFromTextureList(new List<Texture> { MakeTexture(texName, w, h, TextureFormat.D3DFMT_DXT1, px, mips: true) });
            File.WriteAllBytes(path, new YtdFile { TextureDict = td }.Save());
        }

        private static byte[] LegTexture(int w, int h, bool bareLegs, byte fr, byte fg, byte fb)
        {
            // top 45% = shorts fabric, bottom = skin (shorts) or the same fabric (trousers)
            var px = new byte[w * h * 4];
            var rnd = new Random(w + h + (bareLegs ? 1 : 0));
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    bool skin = bareLegs && y >= h * 0.45;
                    int n = rnd.Next(-8, 9);
                    byte r = skin ? (byte)(222 + n / 2) : (byte)Math.Clamp(fr + n, 0, 255);
                    byte g = skin ? (byte)(172 + n / 2) : (byte)Math.Clamp(fg + n, 0, 255);
                    byte b = skin ? (byte)(140 + n / 2) : (byte)Math.Clamp(fb + n, 0, 255);
                    px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255;
                }
            return px;
        }

        private static string LegsYddXml(string name)
        {
            var verts = new StringBuilder(); var idx = new List<int>();
            int seg = 24, rings = 20; int vbase = 0;
            foreach (int leg in new[] { 0, 1 })
            {
                double cxp = leg == 0 ? -0.1 : 0.1;
                for (int r = 0; r <= rings; r++)
                {
                    double z = -1.0 + r / (double)rings; // ankle -> hip
                    for (int sg = 0; sg <= seg; sg++)
                    {
                        double a = sg / (double)seg * Math.PI * 2;
                        double x = cxp + 0.08 * Math.Cos(a), y = 0.08 * Math.Sin(a);
                        double u = sg / (double)seg * 0.5 + leg * 0.5, v = -z;
                        verts.Append("          ").Append(F(x)).Append(' ').Append(F(y)).Append(' ').Append(F(z))
                             .Append("   ").Append(F(Math.Cos(a))).Append(' ').Append(F(Math.Sin(a))).Append(" 0")
                             .Append("   255 255 255 255   ").Append(F(u)).Append(' ').Append(F(v)).Append('\n');
                    }
                }
                int cols = seg + 1;
                for (int r = 0; r < rings; r++)
                    for (int sg = 0; sg < seg; sg++)
                    {
                        int a = vbase + r * cols + sg, b = a + 1, c = a + cols, d = c + 1;
                        idx.AddRange(new[] { a, b, c, b, d, c });
                    }
                vbase += (rings + 1) * cols;
            }
            var ib = string.Join(" ", idx);
            var texName = name.Replace("_u", "").Replace("_r", "") + "_diff";
            return $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<DrawableDictionary>
  <Item>
    <Name>{name}</Name>
    <BoundingSphereCenter x=""0"" y=""0"" z=""-0.5"" />
    <BoundingSphereRadius value=""0.6"" />
    <BoundingBoxMin x=""-0.2"" y=""-0.1"" z=""-1"" />
    <BoundingBoxMax x=""0.2"" y=""0.1"" z=""0"" />
    <LodDistHigh value=""9998"" />
    <LodDistMed value=""9998"" />
    <LodDistLow value=""9998"" />
    <LodDistVlow value=""9998"" />
    <FlagsHigh value=""1"" />
    <FlagsMed value=""0"" />
    <FlagsLow value=""0"" />
    <FlagsVlow value=""0"" />
    <ShaderGroup>
      <Unknown30 value=""8"" />
      <TextureDictionary />
      <Shaders>
        <Item>
          <Name>ped</Name>
          <FileName>ped.sps</FileName>
          <RenderBucket value=""0"" />
          <Parameters>
            <Item name=""DiffuseSampler"" type=""Texture"">
              <Name>{texName}</Name>
            </Item>
          </Parameters>
        </Item>
      </Shaders>
    </ShaderGroup>
    <DrawableModelsHigh>
      <Item>
        <RenderMask value=""255"" />
        <Flags value=""0"" />
        <HasSkin value=""0"" />
        <BoneIndex value=""0"" />
        <Unknown1 value=""0"" />
        <Geometries>
          <Item>
            <ShaderIndex value=""0"" />
            <BoundingBoxMin x=""-0.2"" y=""-0.1"" z=""-1"" w=""0"" />
            <BoundingBoxMax x=""0.2"" y=""0.1"" z=""0"" w=""0"" />
            <VertexBuffer>
              <Flags value=""0"" />
              <Layout type=""GTAV1"">
                <Position />
                <Normal />
                <Colour0 />
                <TexCoord0 />
              </Layout>
              <Data>
{verts}              </Data>
            </VertexBuffer>
            <IndexBuffer>
              <Data>{ib}</Data>
            </IndexBuffer>
          </Item>
        </Geometries>
      </Item>
    </DrawableModelsHigh>
  </Item>
</DrawableDictionary>";
        }

        private static void Ydd1(string path, string drawableName)
        {
            var doc = new XmlDocument(); doc.LoadXml(LegsYddXml(drawableName));
            File.WriteAllBytes(path, XmlMeta.GetData(doc, MetaFormat.Ydd, ""));
        }

        private static string YmtXml(int[] propMasks, int[] texCounts)
        {
            var items = new StringBuilder();
            for (int i = 0; i < propMasks.Length; i++)
            {
                var tex = new StringBuilder();
                for (int t = 0; t < texCounts[i]; t++) tex.Append($@"<Item><texId value=""{(propMasks[i] == 17 ? 1 : 0)}"" /><distribution value=""255"" /></Item>");
                items.Append($@"<Item><propMask value=""{propMasks[i]}"" /><numAlternatives value=""0"" /><aTexData itemType=""CPVTextureData"">{tex}</aTexData><clothData><ownsCloth value=""false"" /></clothData></Item>");
            }
            return $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<CPedVariationInfo>
  <bHasTexVariations value=""true"" />
  <bHasDrawblVariations value=""true"" />
  <bHasLowLODs value=""false"" />
  <bIsSuperLOD value=""false"" />
  <availComp>255 255 255 255 0 255 255 255 255 255 255 255</availComp>
  <aComponentData3 itemType=""CPVComponentData"">
    <Item>
      <numAvailTex value=""{texCounts.Sum()}"" />
      <aDrawblData3 itemType=""CPVDrawblData"">{items}</aDrawblData3>
    </Item>
  </aComponentData3>
  <aSelectionSets itemType=""CPedSelectionSet"" />
  <compInfos itemType=""CComponentInfo"" />
  <propInfo>
    <numAvailProps value=""0"" />
    <aPropMetaData itemType=""CPedPropMetaData"" />
    <aAnchors itemType=""CAnchorProps"" />
  </propInfo>
  <dlcName>ajdintest</dlcName>
</CPedVariationInfo>";
        }

        private static void BuildClothingResource(string dir, Action<string> log)
        {
            var st = Path.Combine(dir, "stream");
            Directory.CreateDirectory(st);
            File.WriteAllText(Path.Combine(dir, "fxmanifest.lua"), "fx_version 'cerulean'\ngame 'gta5'\nlua54 'yes'\n");
            const string P = "mp_m_freemode_01_mp_m_ajdintest^";
            // 000 shorts as _u (bare legs) - must be reported
            Ydd1(Path.Combine(st, P + "lowr_000_u.ydd"), "lowr_000_u");
            Ytd1(Path.Combine(st, P + "lowr_diff_000_a_uni.ytd"), "lowr_diff_000_a_uni", LegTexture(256, 256, true, 40, 60, 140), 256, 256);
            // 001 trousers as _u (covered) - fine
            Ydd1(Path.Combine(st, P + "lowr_001_u.ydd"), "lowr_001_u");
            Ytd1(Path.Combine(st, P + "lowr_diff_001_a_uni.ytd"), "lowr_diff_001_a_uni", LegTexture(256, 256, false, 40, 60, 140), 256, 256);
            // 002 _r with _uni texture - critical
            Ydd1(Path.Combine(st, P + "lowr_002_r.ydd"), "lowr_002_r");
            Ytd1(Path.Combine(st, P + "lowr_diff_002_a_uni.ytd"), "lowr_diff_002_a_uni", LegTexture(256, 256, true, 40, 60, 140), 256, 256);
            // 003 letters a + c (b missing)
            Ydd1(Path.Combine(st, P + "lowr_003_u.ydd"), "lowr_003_u");
            Ytd1(Path.Combine(st, P + "lowr_diff_003_a_uni.ytd"), "lowr_diff_003_a_uni", LegTexture(256, 256, false, 20, 20, 20), 256, 256);
            Ytd1(Path.Combine(st, P + "lowr_diff_003_c_uni.ytd"), "lowr_diff_003_c_uni", LegTexture(256, 256, false, 90, 20, 20), 256, 256);
            // 004 beige / khaki trousers (looks a bit like skin) - must NOT be called bare legs
            Ydd1(Path.Combine(st, P + "lowr_004_u.ydd"), "lowr_004_u");
            Ytd1(Path.Combine(st, P + "lowr_diff_004_a_uni.ytd"), "lowr_diff_004_a_uni", LegTexture(256, 256, false, 195, 175, 125), 256, 256);
            // ymt: 000 says "has skin" but the file is _u (mismatch), 002 has skin (matches _r), 005 does not exist
            try
            {
                var doc = new XmlDocument();
                doc.LoadXml(YmtXml(new[] { 17, 1, 17, 1, 1, 17 }, new[] { 1, 1, 1, 2, 1, 1 }));
                var bytes = XmlMeta.GetData(doc, MetaFormat.RSC, "");
                var ymtPath = Path.Combine(st, "mp_m_freemode_01_mp_m_ajdintest.ymt");
                File.WriteAllBytes(ymtPath, bytes);
                var pf = new PedFile();
                RpfFile.LoadResourceFile(pf, bytes, 2);
                ymtBuilt = pf.VariationInfo?.ComponentData3 != null && pf.VariationInfo.ComponentData3.Any(c => c?.DrawblData3?.Length == 6);
                if (!ymtBuilt) File.Delete(ymtPath);
            }
            catch (Exception ex) { ymtBuilt = false; log("    (testni .ymt: " + ex.Message + ")"); }
        }

        private static void BuildCarResources(string resources)
        {
            var c1 = Path.Combine(resources, "ajdin_cars"); var c2 = Path.Combine(resources, "ajdin_cars2");
            Directory.CreateDirectory(Path.Combine(c1, "data")); Directory.CreateDirectory(Path.Combine(c2, "data"));
            File.WriteAllText(Path.Combine(c1, "fxmanifest.lua"), "fx_version 'cerulean'\ngame 'gta5'\nfiles { 'data/*.meta' }\ndata_file 'VEHICLE_METADATA_FILE' 'data/vehicles.meta'\ndata_file 'CARCOLS_FILE' 'data/carcols.meta'\ndata_file 'VEHICLE_VARIATION_FILE' 'data/carvariations.meta'\n");
            File.WriteAllText(Path.Combine(c2, "fxmanifest.lua"), "fx_version 'cerulean'\ngame 'gta5'\nfiles { 'data/*.meta' }\n");
            File.WriteAllText(Path.Combine(c1, "data", "vehicles.meta"), "<?xml version=\"1.0\"?>\n<CVehicleModelInfo__InitDataList><InitDatas><Item><modelName>ajdinghost</modelName><txdName>ajdinghost</txdName><handlingId>AJDINGHOST</handlingId><lodDistances content=\"float_array\">15 30 60 120 500</lodDistances></Item></InitDatas></CVehicleModelInfo__InitDataList>");
            File.WriteAllText(Path.Combine(c1, "data", "carcols.meta"), "<?xml version=\"1.0\"?>\n<CVehicleModelInfoVarGlobal><Kits><Item><kitName>ajdinghost_modkit</kitName><id value=\"777\" /></Item></Kits></CVehicleModelInfoVarGlobal>");
            File.WriteAllText(Path.Combine(c1, "data", "carvariations.meta"), "<?xml version=\"1.0\"?>\n<CVehicleModelInfoVariation><variationData><Item><modelName>ajdinghost</modelName><kits><Item>missing_modkit</Item></kits></Item></variationData></CVehicleModelInfoVariation>");
            File.WriteAllText(Path.Combine(c2, "data", "carcols.meta"), "<?xml version=\"1.0\"?>\n<CVehicleModelInfoVarGlobal><Kits><Item><kitName>othercar_modkit</kitName><id value=\"777\" /></Item></Kits></CVehicleModelInfoVarGlobal>");
        }

        private static byte[] Pattern(int w, int h, bool alpha)
        {
            var px = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    double fx = (double)x / w, fy = (double)y / h;
                    px[i + 0] = (byte)(127 + 120 * Math.Sin(fx * 12.0));              // B
                    px[i + 1] = (byte)(255 * fy);                                      // G
                    px[i + 2] = (byte)(255 * fx);                                      // R
                    px[i + 3] = alpha ? (byte)(255 * (0.5 + 0.5 * Math.Cos(fy * 7.0))) : (byte)255;
                }
            }
            return px;
        }

        private static byte[] Noise(int w, int h, int seed, bool alphaGradient)
        {
            var rnd = new Random(seed);
            var px = new byte[w * h * 4];
            rnd.NextBytes(px);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    px[(y * w + x) * 4 + 3] = alphaGradient ? (byte)(255.0 * x / Math.Max(1, w - 1)) : (byte)255;
            return px;
        }

        /// <summary>Texture with real, compressible detail (soft colour areas + fine stripes) like a real diffuse map.</summary>
        private static byte[] Natural(int w, int h, int seed)
        {
            var rnd = new Random(seed);
            int sw = Math.Max(1, w / 8), sh = Math.Max(1, h / 8);
            var n = new byte[sw * sh * 4];
            rnd.NextBytes(n);
            for (int i = 3; i < n.Length; i += 4) n[i] = 255;
            var b = ImageOps.Resize(n, sw, sh, w, h);
            var p = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    double st = 25 * Math.Sin((x + y * 0.5) * 0.35);
                    for (int c = 0; c < 3; c++) p[i + c] = (byte)Math.Clamp(b[i + c] * 0.7 + 60 + st, 0, 255);
                    p[i + 3] = 255;
                }
            return p;
        }

        /// <summary>Fabric-like texture: smooth base colour + fine weave in brightness (typical clothing diffuse).</summary>
        private static byte[] Fabric(int w, int h)
        {
            var p = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    double l = 1.0 + 0.22 * Math.Sin(x * 1.3) * Math.Sin(y * 1.1);
                    p[i + 2] = (byte)Math.Clamp((120 + 60.0 * x / w) * l, 0, 255);
                    p[i + 1] = (byte)Math.Clamp((80 + 40.0 * y / h) * l, 0, 255);
                    p[i] = (byte)Math.Clamp(60 * l, 0, 255);
                    p[i + 3] = 255;
                }
            return p;
        }

        private static byte[] WithAlphaGradient(byte[] px, int w, int h)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    px[(y * w + x) * 4 + 3] = (byte)(255.0 * x / Math.Max(1, w - 1));
            return px;
        }

        private static byte[] Solid(int w, int h, byte b, byte g, byte r)
        {
            var px = new byte[w * h * 4];
            for (int i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255; }
            return px;
        }

        private static byte[] NormalMap(int w, int h)
        {
            // bumpy surface with fine detail (so it is not "detail free")
            var rnd = new Random(9);
            var px = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    double nx = 0.5 * Math.Sin(x * 0.05), ny = 0.5 * Math.Cos(y * 0.04), nz = 1.0;
                    double l = Math.Sqrt(nx * nx + ny * ny + nz * nz); nx /= l; ny /= l; nz /= l;
                    int i = (y * w + x) * 4;
                    px[i] = (byte)Math.Round((nz + 1) * 127.5); px[i + 1] = (byte)Math.Round((ny + 1) * 127.5); px[i + 2] = (byte)Math.Round((nx + 1) * 127.5); px[i + 3] = 255;
                }
            return px;
        }

        private static byte[] Cutout(int w, int h)
        {
            // thin lace / grass pattern with hard alpha (0 or 255)
            var px = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    bool on = (x % 16) < 3 || ((x + y) % 37) < 2;
                    px[i] = 40; px[i + 1] = 160; px[i + 2] = 60; px[i + 3] = on ? (byte)255 : (byte)0;
                }
            return px;
        }

        private static Texture MakeTexture(string name, int w, int h, TextureFormat fmt, byte[] bgra, bool mips)
        {
            bool bc = TextureTools.IsBlockCompressed(fmt);
            int levels = mips ? ImageOps.MipCount(w, h, bc) : 1;
            var chain = ImageOps.BuildMips(bgra, w, h, levels);
            var data = TextureTools.EncodeChain(chain, fmt);
            var t = new Texture
            {
                Name = name,
                NameHash = JenkHash.GenHash(name.ToLowerInvariant()),
                Width = (ushort)w,
                Height = (ushort)h,
                Depth = 1,
                Format = fmt,
                Levels = (byte)levels,
                Stride = TextureTools.ComputeStride(fmt, w, h),
                Data = new TextureData { FullData = data }
            };
            return t;
        }

        private static double Psnr(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return 0;
            double se = 0; int n = 0;
            for (int i = 0; i < a.Length; i += 4)
            {
                for (int c = 0; c < 3; c++) { double d = a[i + c] - b[i + c]; se += d * d; n++; }
            }
            double mse = se / n;
            return mse <= 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
        }

        private static string F(double v) => v.ToString("0.######", Inv);

        private static string SphereDrawableXml(string name, int seg, int rings, float r)
        {
            var verts = new StringBuilder();
            var idx = new List<int>();
            // (seg+1) columns so the UV seam has duplicated positions with different U
            for (int y = 0; y <= rings; y++)
            {
                double v = (double)y / rings;
                double th = v * Math.PI;
                for (int x = 0; x <= seg; x++)
                {
                    double u = (double)x / seg;
                    double ph = u * Math.PI * 2;
                    double nx = Math.Sin(th) * Math.Cos(ph), ny = Math.Sin(th) * Math.Sin(ph), nz = Math.Cos(th);
                    verts.Append("          ").Append(F(nx * r)).Append(' ').Append(F(ny * r)).Append(' ').Append(F(nz * r))
                         .Append("   ").Append(F(nx)).Append(' ').Append(F(ny)).Append(' ').Append(F(nz))
                         .Append("   255 255 255 255   ").Append(F(u)).Append(' ').Append(F(v)).Append('\n');
                }
            }
            int cols = seg + 1;
            for (int y = 0; y < rings; y++)
                for (int x = 0; x < seg; x++)
                {
                    int a = y * cols + x, b = a + 1, c = a + cols, d = c + 1;
                    if (y != 0) { idx.Add(a); idx.Add(c); idx.Add(b); }
                    if (y != rings - 1) { idx.Add(b); idx.Add(c); idx.Add(d); }
                }
            // split into geometries of <= 65535 vertices: here one geometry is enough (161*129 = 20769)
            var ib = new StringBuilder();
            for (int i = 0; i < idx.Count; i++) { ib.Append(idx[i]).Append(i % 24 == 23 ? "\n" : " "); }

            return $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<Drawable>
  <Name>{name}</Name>
  <BoundingSphereCenter x=""0"" y=""0"" z=""0"" />
  <BoundingSphereRadius value=""{F(r)}"" />
  <BoundingBoxMin x=""{F(-r)}"" y=""{F(-r)}"" z=""{F(-r)}"" />
  <BoundingBoxMax x=""{F(r)}"" y=""{F(r)}"" z=""{F(r)}"" />
  <LodDistHigh value=""9998"" />
  <LodDistMed value=""9998"" />
  <LodDistLow value=""9998"" />
  <LodDistVlow value=""9998"" />
  <FlagsHigh value=""1"" />
  <FlagsMed value=""0"" />
  <FlagsLow value=""0"" />
  <FlagsVlow value=""0"" />
  <ShaderGroup>
    <Unknown30 value=""8"" />
    <TextureDictionary />
    <Shaders>
      <Item>
        <Name>default</Name>
        <FileName>default.sps</FileName>
        <RenderBucket value=""0"" />
        <Parameters>
          <Item name=""DiffuseSampler"" type=""Texture"">
            <Name>big_diffuse</Name>
          </Item>
          <Item name=""BumpSampler"" type=""Texture"">
            <Name>test_n</Name>
          </Item>
          <Item name=""TintPaletteSampler"" type=""Texture"">
            <Name>ajdin_colors</Name>
          </Item>
        </Parameters>
      </Item>
    </Shaders>
  </ShaderGroup>
  <DrawableModelsHigh>
    <Item>
      <RenderMask value=""255"" />
      <Flags value=""0"" />
      <HasSkin value=""0"" />
      <BoneIndex value=""0"" />
      <Unknown1 value=""0"" />
      <Geometries>
        <Item>
          <ShaderIndex value=""0"" />
          <BoundingBoxMin x=""{F(-r)}"" y=""{F(-r)}"" z=""{F(-r)}"" w=""0"" />
          <BoundingBoxMax x=""{F(r)}"" y=""{F(r)}"" z=""{F(r)}"" w=""0"" />
          <VertexBuffer>
            <Flags value=""0"" />
            <Layout type=""GTAV1"">
              <Position />
              <Normal />
              <Colour0 />
              <TexCoord0 />
            </Layout>
            <Data>
{verts}            </Data>
          </VertexBuffer>
          <IndexBuffer>
            <Data>
{ib}
            </Data>
          </IndexBuffer>
        </Item>
      </Geometries>
    </Item>
  </DrawableModelsHigh>
</Drawable>";
        }

        private static string YtypXml() => @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapTypes>
  <extensions />
  <archetypes>
    <Item type=""CBaseArchetypeDef"">
      <lodDist value=""1000"" />
      <flags value=""0"" />
      <specialAttribute value=""0"" />
      <bbMin x=""-0.5"" y=""-0.5"" z=""-0.5"" />
      <bbMax x=""0.5"" y=""0.5"" z=""0.5"" />
      <bsCentre x=""0"" y=""0"" z=""0"" />
      <bsRadius value=""0.866"" />
      <hdTextureDist value=""1000"" />
      <name>ajdin_test_prop</name>
      <textureDictionary>ajdin_test_prop</textureDictionary>
      <clipDictionary />
      <drawableDictionary />
      <physicsDictionary />
      <assetType>ASSET_TYPE_DRAWABLE</assetType>
      <assetName>ajdin_test_prop</assetName>
      <extensions />
    </Item>
  </archetypes>
  <name>ajdin_test_types</name>
  <dependencies />
  <compositeEntityTypes />
</CMapTypes>";

        private static string Entity(double x, double y, double z) => $@"
    <Item type=""CEntityDef"">
      <archetypeName>ajdin_test_prop</archetypeName>
      <flags value=""32"" />
      <guid value=""0"" />
      <position x=""{F(x)}"" y=""{F(y)}"" z=""{F(z)}"" />
      <rotation x=""0"" y=""0"" z=""0"" w=""1"" />
      <scaleXY value=""1"" />
      <scaleZ value=""1"" />
      <parentIndex value=""-1"" />
      <lodDist value=""1000"" />
      <childLodDist value=""0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
      <numChildren value=""0"" />
      <priorityLevel>PRI_REQUIRED</priorityLevel>
      <extensions />
      <ambientOcclusionMultiplier value=""255"" />
      <artificialAmbientOcclusion value=""255"" />
      <tintValue value=""0"" />
    </Item>";

        private static string YmapXml() => $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData>
  <name>ajdin_test_map</name>
  <parent />
  <flags value=""0"" />
  <contentFlags value=""1"" />
  <streamingExtentsMin x=""-5000"" y=""-5000"" z=""-500"" />
  <streamingExtentsMax x=""5000"" y=""5000"" z=""500"" />
  <entitiesExtentsMin x=""-5000"" y=""-5000"" z=""-500"" />
  <entitiesExtentsMax x=""5000"" y=""5000"" z=""500"" />
  <entities>{Entity(100, 200, 30)}{Entity(100, 200, 30)}{Entity(110, 200, 30)}{Entity(110, 200, 30)}{Entity(120, 205, 31)}
  </entities>
  <containerLods />
  <boxOccluders />
  <occludeModels />
  <physicsDictionaries />
  <instancedData>
    <ImapLink />
    <PropInstanceList />
    <GrassInstanceList />
  </instancedData>
  <timeCycleModifiers />
  <carGenerators />
  <LODLightsSOA>
    <direction />
    <falloff />
    <falloffExponent />
    <timeAndStateFlags />
    <hash />
    <coneInnerAngle />
    <coneOuterAngleOrCapExt />
    <coronaIntensity />
  </LODLightsSOA>
  <DistantLODLightsSOA>
    <position />
    <RGBI />
    <numStreetLights value=""0"" />
    <category value=""0"" />
  </DistantLODLightsSOA>
  <block>
    <version value=""0"" />
    <flags value=""0"" />
    <name>ajdin_test_map</name>
    <exportedBy>Ajdin GTA Optimizer</exportedBy>
    <owner />
    <time />
  </block>
</CMapData>";
    }
}
