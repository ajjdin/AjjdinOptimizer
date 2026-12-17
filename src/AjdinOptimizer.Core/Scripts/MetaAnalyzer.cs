using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using AjdinOptimizer.Model;

namespace AjdinOptimizer.Scripts
{
    /// <summary>Checks data files that influence rendering cost (vehicles.meta lodDistances).</summary>
    public static class MetaAnalyzer
    {
        /// <summary>
        /// vehicles.meta &lt;lodDistances&gt; = distances where L0 (_hi.yft), L1..L4 (.yft High/Med/Low/VLow) switch.
        /// Vanilla cars use about "15 30 60 120 500". Huge values keep the heaviest model on screen far away.
        /// </summary>
        public static void AnalyzeVehiclesMeta(string path, string rel, List<Issue> issues)
        {
            XDocument doc;
            try { doc = XDocument.Load(path); }
            catch (Exception ex)
            {
                issues.Add(new Issue(IssueSeverity.Warning, "META_PARSE", "vehicles.meta se ne može pročitati: " + ex.Message, rel));
                return;
            }
            foreach (var item in doc.Descendants("Item"))
            {
                var model = item.Element("modelName")?.Value?.Trim();
                var lod = item.Element("lodDistances")?.Value;
                if (string.IsNullOrEmpty(model) || lod == null) continue;
                var vals = lod.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                    .Select(v => float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : -1f)
                    .Where(f => f >= 0).ToArray();
                if (vals.Length == 0) continue;
                if (vals.Length < 5)
                    issues.Add(new Issue(IssueSeverity.Info, "VEH_LODDIST_COUNT", $"'{model}': lodDistances ima {vals.Length} vrijednosti (vanilla ima 5: L0-L4).", rel));
                if (vals[0] > 30f)
                    issues.Add(new Issue(IssueSeverity.Warning, "VEH_LODDIST_L0", $"'{model}': L0 (_hi model) se crta do {vals[0]:0} m - vanilla ~15 m. Preporuka: 15 30 60 120 500.", rel));
                if (vals.Length >= 2 && vals[1] > 80f)
                    issues.Add(new Issue(IssueSeverity.Info, "VEH_LODDIST_L1", $"'{model}': L1 do {vals[1]:0} m - vanilla ~30 m.", rel));
                if (vals.Last() > 1000f)
                    issues.Add(new Issue(IssueSeverity.Info, "VEH_LODDIST_MAX", $"'{model}': zadnji LOD do {vals.Last():0} m - vanilla 500 m.", rel));
                for (int i = 1; i < vals.Length; i++)
                {
                    if (vals[i] < vals[i - 1])
                    {
                        issues.Add(new Issue(IssueSeverity.Warning, "VEH_LODDIST_ORDER", $"'{model}': lodDistances nisu rastuće ({lod.Trim()}).", rel));
                        break;
                    }
                }
            }
        }
    }
}
