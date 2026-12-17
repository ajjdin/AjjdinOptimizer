using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AjdinOptimizer.Engine;
using AjdinOptimizer.Model;
using AjdinOptimizer.Report;
using AjdinOptimizer.Settings;

namespace AjdinOptimizer.Cli
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;

            if (args.Length == 0 || args[0] == "-h" || args[0] == "--help" || args[0] == "help")
            {
                PrintHelp();
                return 0;
            }

            var cmd = args[0].ToLowerInvariant();
            try
            {
                switch (cmd)
                {
                    case "selftest":
                        return SelfTest.Run(Console.WriteLine, args.Length > 1 ? args[1] : null) ? 0 : 1;
                    case "preset":
                        {
                            var p = args.Length > 1 ? ParsePreset(args[1]) : OptimizerPreset.Balanced;
                            var json = OptimizerSettings.FromPreset(p).ToJson();
                            if (args.Length > 2) { File.WriteAllText(args[2], json); Console.WriteLine("Sačuvano: " + args[2]); }
                            else Console.WriteLine(json);
                            return 0;
                        }
                    case "analyze":
                    case "optimize":
                        return RunEngine(cmd == "analyze", args.Skip(1).ToArray());
                    default:
                        Console.WriteLine("Nepoznata komanda: " + cmd);
                        PrintHelp();
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("GREŠKA: " + ex.Message);
                Console.ResetColor();
                return 1;
            }
        }

        private static OptimizerPreset ParsePreset(string s)
        {
            switch (s.ToLowerInvariant())
            {
                case "safe": case "sigurno": return OptimizerPreset.Safe;
                case "aggressive": case "agresivno": case "max": return OptimizerPreset.Aggressive;
                default: return OptimizerPreset.Balanced;
            }
        }

        private static int RunEngine(bool analyzeOnly, string[] a)
        {
            string input = null, output = null, report = null, config = null;
            var preset = OptimizerPreset.Balanced;
            OptimizerSettings s = null;
            for (int i = 0; i < a.Length; i++)
            {
                string arg = a[i];
                string Next() => i + 1 < a.Length ? a[++i] : throw new ArgumentException("Nedostaje vrijednost za " + arg);
                switch (arg.ToLowerInvariant())
                {
                    case "--out": case "-o": output = Next(); break;
                    case "--preset": case "-p": preset = ParsePreset(Next()); break;
                    case "--config": case "-c": config = Next(); break;
                    case "--report": case "-r": report = Next(); break;
                    case "--texconv": case "--threads": case "--budget": case "--tex-max":
                    case "--tex-vehicle": case "--tex-clothing": case "--tex-map": case "--tex-prop":
                        i++; // value is applied in the second pass
                        break;
                    default:
                        if (!arg.StartsWith("--")) { input = arg; break; }
                        // flags that override the preset are applied after it is loaded
                        break;
                }
            }
            if (input == null) throw new ArgumentException("Navedi folder ili fajl.");

            s = config != null ? OptimizerSettings.Load(config) : OptimizerSettings.FromPreset(preset);
            for (int i = 0; i < a.Length; i++)
            {
                string arg = a[i].ToLowerInvariant();
                string Next() => i + 1 < a.Length ? a[++i] : "";
                switch (arg)
                {
                    case "--inplace": s.InPlace = true; break;
                    case "--no-textures": s.OptimizeTextures = false; break;
                    case "--no-lods": s.GenerateLods = false; s.ReduceVehicleNonHi = false; break;
                    case "--no-maps": s.OptimizeMaps = false; break;
                    case "--no-scripts": s.AnalyzeScripts = false; break;
                    case "--no-validate": s.ValidateAssets = false; break;
                    case "--no-heatmap": s.BuildHeatMap = false; break;
                    case "--clothing-lods": s.GenerateLodsForClothing = true; break;
                    case "--no-copy": s.CopyUnchangedFiles = false; break;
                    case "--no-texconv": s.UseTexconv = false; break;
                    case "--texconv": s.TexconvPath = Next(); break;
                    case "--threads": s.MaxThreads = int.Parse(Next()); break;
                    case "--budget": s.PhysicalBudgetMiB = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--tex-max":
                        {
                            int v = int.Parse(Next());
                            s.MaxTextureVehicle = s.MaxTextureVehicleHi = s.MaxTextureClothing = s.MaxTextureProp = s.MaxTextureMap = s.MaxTextureWeapon = s.MaxTextureDefault = v;
                            break;
                        }
                    case "--tex-vehicle": s.MaxTextureVehicle = int.Parse(Next()); break;
                    case "--tex-clothing": s.MaxTextureClothing = int.Parse(Next()); break;
                    case "--tex-map": s.MaxTextureMap = int.Parse(Next()); break;
                    case "--tex-prop": s.MaxTextureProp = int.Parse(Next()); break;
                }
            }
            s.AnalyzeOnly = analyzeOnly;

            var engine = new OptimizerEngine(s);
            engine.Log += m => Console.WriteLine(m);
            int lastPct = -1;
            engine.Progress += p =>
            {
                int pct = (int)p.Percent;
                if (pct / 5 != lastPct / 5) { lastPct = pct; Console.WriteLine($"  ... {pct}% ({p.Done}/{p.Total})"); }
            };

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (o, e) => { e.Cancel = true; cts.Cancel(); Console.WriteLine("Prekidam..."); };

            var r = engine.Run(input, output, cts.Token);

            report ??= Path.Combine(r.ReportDirectory, "ajdin_optimizer_report.html");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report)));
                ReportWriter.WriteHtml(r, report);
                ReportWriter.WriteJson(r, Path.ChangeExtension(report, ".json"));
                Console.WriteLine("Izvještaj: " + Path.GetFullPath(report));
            }
            catch (Exception ex) { Console.WriteLine("Izvještaj nije sačuvan: " + ex.Message); }

            int crit = r.CountIssues(IssueSeverity.Critical), warn = r.CountIssues(IssueSeverity.Warning);
            Console.WriteLine($"Kritično: {crit}, upozorenja: {warn}");
            foreach (var i in r.AllIssues.Where(x => x.Severity == IssueSeverity.Critical).Take(15)) Console.WriteLine("  ! " + i);
            if (!string.IsNullOrEmpty(r.HeatMapPath)) Console.WriteLine("Mapa opterećenja: " + r.HeatMapPath);
            return r.FilesFailed > 0 ? 3 : 0;
        }

        private static void PrintHelp()
        {
            Console.WriteLine(@"AJDIN GTA OPTIMIZER - FiveM / GTA V asset optimizer

Komande:
  ajdinopt analyze  <folder|fajl> [opcije]   samo analiza + HTML izvještaj
  ajdinopt optimize <folder|fajl> [opcije]   optimizacija (output u <folder>_optimized)
  ajdinopt preset   [safe|balanced|aggressive] [config.json]   ispiši/sačuvaj postavke
  ajdinopt selftest [radni_folder]           generiše testne GTA fajlove i provjeri sve

Opcije:
  -o, --out <folder>        output folder
  -p, --preset <ime>        safe | balanced | aggressive   (default balanced)
  -c, --config <json>       postavke iz JSON fajla (vidi 'preset')
  -r, --report <fajl.html>  gdje sačuvati izvještaj
  --inplace                 prepiši originale (backup ide u _ajdin_backup_*)
  --tex-max <px>            max veličina teksture za sve kategorije
  --tex-vehicle/--tex-clothing/--tex-map/--tex-prop <px>
  --budget <MiB>            fizički memorijski budžet po assetu (default 15.5)
  --no-textures --no-lods --no-maps --no-scripts --no-copy --no-texconv --no-validate --no-heatmap
  --clothing-lods           generiši LOD-ove i za odjeću (default isključeno)
  --texconv <put>           putanja do texconv.exe
  --threads <n>             broj paralelnih fajlova

Primjeri:
  ajdinopt analyze  ""C:\FXServer\server-data\resources""
  ajdinopt optimize ""C:\FXServer\server-data\resources\[cars]"" -p balanced
  ajdinopt optimize ""D:\mlo\my_mlo"" --tex-map 1024 --out ""D:\mlo\my_mlo_fixed""");
        }
    }
}
