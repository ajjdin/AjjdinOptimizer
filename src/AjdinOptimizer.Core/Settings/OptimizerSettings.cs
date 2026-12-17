using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AjdinOptimizer.Settings
{
    public enum OptimizerPreset
    {
        Safe,
        Balanced,
        Aggressive,
        Custom
    }

    public enum AssetCategory
    {
        Unknown,
        Vehicle,
        VehicleHi,      // name_hi.yft / name+hi.ytd
        Clothing,       // ydd + clothing ytd (jbib_diff_000_a_uni ...)
        Prop,           // standalone ydr / ytd
        Map,            // assets inside a resource that has ymap/ytyp (MLO, mapping)
        Weapon,         // w_*.ydr / w_*.ytd
        Ped
    }

    /// <summary>
    /// All options of the optimizer. Defaults = "Balanced" preset.
    /// Values come from Cfx.re/FiveM community recommendations:
    ///  - keep every streamed asset under 16 MiB physical/virtual memory (FiveM "oversized asset" warning)
    ///  - 4K textures -> 2K, compressed DXT/BC formats, A8R8G8B8 only when really needed
    ///  - script_rt_* textures must stay uncompressed and untouched
    ///  - non power-of-two textures can glitch
    ///  - vehicles need L0-L4 LODs, the non _hi .yft should be lighter than _hi.yft
    ///  - maps: sane lodDist, correct streaming extents, no duplicated entities
    /// </summary>
    public class OptimizerSettings
    {
        public OptimizerPreset Preset { get; set; } = OptimizerPreset.Balanced;

        // ---------------- general ----------------
        /// <summary>Only analyse and report, never write files.</summary>
        public bool AnalyzeOnly { get; set; } = false;
        /// <summary>Write optimized files over the originals (a backup copy is made first).</summary>
        public bool InPlace { get; set; } = false;
        /// <summary>Copy files that were not changed into the output folder, so the output is a drop-in replacement.</summary>
        public bool CopyUnchangedFiles { get; set; } = true;
        /// <summary>Never write a result that is bigger than the original file.</summary>
        public bool KeepOriginalIfBigger { get; set; } = true;
        public int MaxThreads { get; set; } = Math.Max(1, Environment.ProcessorCount);

        // ---------------- textures ----------------
        public bool OptimizeTextures { get; set; } = true;
        public int MaxTextureVehicle { get; set; } = 2048;
        public int MaxTextureVehicleHi { get; set; } = 2048;
        public int MaxTextureClothing { get; set; } = 2048;
        public int MaxTextureProp { get; set; } = 2048;
        public int MaxTextureMap { get; set; } = 2048;
        public int MaxTextureWeapon { get; set; } = 2048;
        public int MaxTextureDefault { get; set; } = 2048;
        /// <summary>Specular/detail maps are scaled with this factor relative to the category max (0.5 = half size).</summary>
        public float SpecularScale { get; set; } = 1.0f;
        /// <summary>Textures this size or smaller are never downscaled.</summary>
        public int MinTextureSize { get; set; } = 256;
        /// <summary>Convert A8R8G8B8 / X8R8G8B8 / A8B8G8R8 textures to DXT1 (opaque) or DXT5 (alpha).</summary>
        public bool CompressUncompressed { get; set; } = true;
        /// <summary>Resize non power-of-two textures (e.g. 1000x1000 -> 1024x1024).</summary>
        public bool FixNonPowerOfTwo { get; set; } = true;
        /// <summary>Build a full mip chain for textures that have only one level.</summary>
        public bool GenerateMissingMips { get; set; } = true;
        /// <summary>
        /// Allow shrinking textures WITH real detail to fit the memory budget. Off by default:
        /// the optimizer then only reports which textures would have to be smaller.
        /// </summary>
        public bool FitMemoryBudget { get; set; } = false;
        /// <summary>Halve textures that provably have no detail at their resolution (upscaled "fake 4K", blurry textures).</summary>
        public bool SmartDownscale { get; set; } = true;
        /// <summary>Minimum PSNR (dB) of "halve and scale back up" vs the original for the smart downscale.</summary>
        public double SmartMinPsnr { get; set; } = 40.0;
        /// <summary>Minimum PSNR (dB) of the 1% worst 8x8 tiles for the smart downscale (no local detail loss).</summary>
        public double SmartMinWorstTiles { get; set; } = 35.0;
        /// <summary>DXT5/DXT3 with fully opaque alpha -> DXT1 (bit exact).</summary>
        public bool LosslessTranscode { get; set; } = true;
        /// <summary>Single colour textures -> 4x4 of the same colour.</summary>
        public bool ShrinkSolidColor { get; set; } = true;
        /// <summary>Re-normalize normal map mipmaps (keeps the shading identical at distance).</summary>
        public bool RenormalizeNormalMips { get; set; } = true;
        /// <summary>Compare every re-encoded texture with the intended result and keep the original if it would be visible.</summary>
        public bool QualityGuard { get; set; } = true;
        public double QualityMinPsnr { get; set; } = 36.0;
        public double QualityMinWorstTiles { get; set; } = 30.0;
        /// <summary>Physical (GPU) memory budget per asset in MiB (FiveM warns above 16).</summary>
        public double PhysicalBudgetMiB { get; set; } = 15.5;
        /// <summary>Use Microsoft texconv.exe (DirectXTex) for re-encoding when it is available (better quality + BC7).</summary>
        public bool UseTexconv { get; set; } = true;
        /// <summary>Path to texconv.exe. Empty = look in ./tools/texconv.exe next to the program.</summary>
        public string TexconvPath { get; set; } = "";

        // ---------------- geometry / LOD ----------------
        public bool OptimizeGeometry { get; set; } = true;
        /// <summary>Generate Med/Low/VLow LODs for drawables that only have a High LOD.</summary>
        public bool GenerateLods { get; set; } = true;
        public bool GenerateLodsForVehicles { get; set; } = true;
        public bool GenerateLodsForProps { get; set; } = true;
        public bool GenerateLodsForMaps { get; set; } = true;
        /// <summary>Clothing LODs are off by default (ped LOD handling is different, safer to leave).</summary>
        public bool GenerateLodsForClothing { get; set; } = false;
        /// <summary>Triangle ratio of Med / Low / VLow compared to High.</summary>
        public float LodRatioMed { get; set; } = 0.50f;
        public float LodRatioLow { get; set; } = 0.25f;
        public float LodRatioVLow { get; set; } = 0.10f;
        /// <summary>Maximal geometric error per LOD level, as a fraction of the model bounding box diagonal.</summary>
        public float LodMaxErrorMed { get; set; } = 0.010f;
        public float LodMaxErrorLow { get; set; } = 0.025f;
        public float LodMaxErrorVLow { get; set; } = 0.060f;
        /// <summary>Drawables with fewer triangles than this do not get LODs.</summary>
        public int MinTrianglesForLods { get; set; } = 500;
        /// <summary>If name.yft has the same High model as name_hi.yft, reduce name.yft High to this ratio.</summary>
        public bool ReduceVehicleNonHi { get; set; } = true;
        public float VehicleNonHiRatio { get; set; } = 0.60f;
        /// <summary>Lock open borders (no cracks between sub-meshes). If false only straight borders may move.</summary>
        public bool LockBorders { get; set; } = false;

        // ---------------- maps / MLO ----------------
        public bool OptimizeMaps { get; set; } = true;
        public bool RemoveDuplicateEntities { get; set; } = true;
        public bool ClampLodDistances { get; set; } = true;
        public bool RecalculateExtents { get; set; } = true;

        // ---------------- scripts ----------------
        public bool AnalyzeScripts { get; set; } = true;

        // ---------------- error finder / heat map ----------------
        /// <summary>Clothing (_u/_r, skin on legs, ymt), vehicle meta (models, modkits, data_file) checks.</summary>
        public bool ValidateAssets { get; set; } = true;
        public bool BuildHeatMap { get; set; } = true;
        public int HeatMapCellSize { get; set; } = 100;
        /// <summary>Optional map picture under the heat map (e.g. your own GTA map image).</summary>
        public string HeatMapBackground { get; set; } = "";
        /// <summary>World coordinates of the picture edges: minX, minY, maxX, maxY.</summary>
        public float[] HeatMapImageBounds { get; set; } = new float[] { -4000, -4500, 4500, 8500 };

        // ---------------- warnings thresholds ----------------
        public int WarnVehicleTriangles { get; set; } = 300_000;
        public int WarnClothingTriangles { get; set; } = 40_000;
        public int WarnPropTriangles { get; set; } = 60_000;
        public double WarnMemoryMiB { get; set; } = 16.0;

        public int GetMaxTextureSize(AssetCategory cat)
        {
            switch (cat)
            {
                case AssetCategory.Vehicle: return MaxTextureVehicle;
                case AssetCategory.VehicleHi: return MaxTextureVehicleHi;
                case AssetCategory.Clothing: return MaxTextureClothing;
                case AssetCategory.Ped: return MaxTextureClothing;
                case AssetCategory.Prop: return MaxTextureProp;
                case AssetCategory.Map: return MaxTextureMap;
                case AssetCategory.Weapon: return MaxTextureWeapon;
                default: return MaxTextureDefault;
            }
        }

        public bool LodsEnabledFor(AssetCategory cat)
        {
            if (!OptimizeGeometry || !GenerateLods) return false;
            switch (cat)
            {
                case AssetCategory.Vehicle:
                case AssetCategory.VehicleHi: return GenerateLodsForVehicles;
                case AssetCategory.Prop:
                case AssetCategory.Weapon: return GenerateLodsForProps;
                case AssetCategory.Map: return GenerateLodsForMaps;
                case AssetCategory.Clothing:
                case AssetCategory.Ped: return GenerateLodsForClothing;
                default: return GenerateLodsForProps;
            }
        }

        public static OptimizerSettings FromPreset(OptimizerPreset preset)
        {
            var s = new OptimizerSettings { Preset = preset };
            switch (preset)
            {
                case OptimizerPreset.Safe:
                    // only textures above 2K are touched (+ bit exact tricks), no geometry changes, no map edits except duplicates
                    s.FitMemoryBudget = false;
                    s.SmartDownscale = false;
                    s.GenerateLods = false;
                    s.ReduceVehicleNonHi = false;
                    s.ClampLodDistances = false;
                    s.RecalculateExtents = false;
                    s.GenerateMissingMips = false;
                    s.FixNonPowerOfTwo = false;
                    s.LockBorders = true;
                    break;
                case OptimizerPreset.Balanced:
                    break;
                case OptimizerPreset.Aggressive:
                    s.FitMemoryBudget = true;
                    s.QualityMinPsnr = 30.0;
                    s.QualityMinWorstTiles = 25.0;
                    s.SmartMinPsnr = 38.0;
                    s.SmartMinWorstTiles = 32.0;
                    s.MaxTextureVehicle = 1024;
                    s.MaxTextureVehicleHi = 2048;
                    s.MaxTextureClothing = 1024;
                    s.MaxTextureProp = 1024;
                    s.MaxTextureMap = 1024;
                    s.MaxTextureWeapon = 1024;
                    s.MaxTextureDefault = 1024;
                    s.SpecularScale = 0.5f;
                    s.PhysicalBudgetMiB = 8.0;
                    s.LodRatioMed = 0.40f;
                    s.LodRatioLow = 0.18f;
                    s.LodRatioVLow = 0.06f;
                    s.LodMaxErrorMed = 0.015f;
                    s.LodMaxErrorLow = 0.035f;
                    s.LodMaxErrorVLow = 0.080f;
                    s.VehicleNonHiRatio = 0.45f;
                    s.MinTrianglesForLods = 300;
                    break;
            }
            return s;
        }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

        public static OptimizerSettings FromJson(string json) => JsonSerializer.Deserialize<OptimizerSettings>(json, JsonOpts);

        public void Save(string path) => File.WriteAllText(path, ToJson());

        public static OptimizerSettings Load(string path) => FromJson(File.ReadAllText(path));

        public OptimizerSettings Clone() => FromJson(ToJson());
    }
}
