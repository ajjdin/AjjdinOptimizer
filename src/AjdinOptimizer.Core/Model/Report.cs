using System;
using System.Collections.Generic;
using System.Linq;
using AjdinOptimizer.Settings;

namespace AjdinOptimizer.Model
{
    public enum IssueSeverity
    {
        Info,
        Warning,
        Critical
    }

    public class Issue
    {
        public IssueSeverity Severity { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public string File { get; set; }
        public int Line { get; set; }
        /// <summary>Optional preview image (absolute path) that shows the problem.</summary>
        public string ImagePath { get; set; }

        public Issue() { }
        public Issue(IssueSeverity sev, string code, string message, string file = null, int line = 0)
        {
            Severity = sev; Code = code; Message = message; File = file; Line = line;
        }

        public override string ToString()
        {
            var loc = string.IsNullOrEmpty(File) ? "" : (Line > 0 ? $"{File}:{Line} " : File + " ");
            return $"[{Severity}] {loc}{Message}";
        }
    }

    /// <summary>Memory info read from the RSC7 header (what FiveM shows as virtual/physical memory).</summary>
    public class ResourceMemory
    {
        public long FileSize { get; set; }
        public long VirtualBytes { get; set; }   // system segment
        public long PhysicalBytes { get; set; }  // graphics segment
        public int Version { get; set; }
        public bool IsResource { get; set; }

        public double VirtualMiB => VirtualBytes / 1048576.0;
        public double PhysicalMiB => PhysicalBytes / 1048576.0;
        public double TotalMiB => (VirtualBytes + PhysicalBytes) / 1048576.0;
    }

    public class TextureChange
    {
        public string Name { get; set; }
        public string Before { get; set; }
        public string After { get; set; }
        public long BytesBefore { get; set; }
        public long BytesAfter { get; set; }
        public string Method { get; set; }
    }

    public class LodChange
    {
        public string Drawable { get; set; }
        public string Level { get; set; }
        public int TrianglesBefore { get; set; }
        public int TrianglesAfter { get; set; }
    }

    public class FileReport
    {
        public string RelativePath { get; set; }
        public string Extension { get; set; }
        public AssetCategory Category { get; set; }
        public ResourceMemory Before { get; set; }
        public ResourceMemory After { get; set; }
        public bool Changed { get; set; }
        public bool Failed { get; set; }
        public string Error { get; set; }
        public double Seconds { get; set; }

        public int TextureCount { get; set; }
        public int TrianglesHigh { get; set; }
        public int TrianglesAllLods { get; set; }
        public string LodLevels { get; set; }

        public List<TextureChange> Textures { get; } = new List<TextureChange>();
        public List<LodChange> Lods { get; } = new List<LodChange>();
        public List<Issue> Issues { get; } = new List<Issue>();
        public List<string> Actions { get; } = new List<string>();

        /// <summary>Clears everything collected during processing (used when a file is processed again with other options).</summary>
        public void ResetForRetry()
        {
            lock (Issues) Issues.Clear();
            lock (Actions) Actions.Clear();
            lock (Textures) Textures.Clear();
            lock (Lods) Lods.Clear();
            TextureCount = 0; TrianglesHigh = 0; TrianglesAllLods = 0; LodLevels = null;
        }

        public void AddIssue(IssueSeverity sev, string code, string msg, int line = 0)
        {
            lock (Issues) Issues.Add(new Issue(sev, code, msg, RelativePath, line));
        }
        public void AddAction(string msg)
        {
            lock (Actions) Actions.Add(msg);
        }
    }

    public class RunReport
    {
        public DateTime Started { get; set; } = DateTime.Now;
        public DateTime Finished { get; set; }
        public string InputPath { get; set; }
        public string OutputPath { get; set; }
        /// <summary>Folder that holds the input files (the folder itself, or the folder of a single input file).</summary>
        public string InputRoot { get; set; }
        /// <summary>Backup folder of the originals in in-place mode.</summary>
        public string BackupPath { get; set; }
        /// <summary>Where report, heat map and preview images are written.</summary>
        public string ReportDirectory { get; set; }
        public string HeatMapPath { get; set; }
        /// <summary>Top places of the heat map, ready to show ("X 100, Y 200: 120 MiB - resource").</summary>
        public List<string> HotSpots { get; } = new List<string>();
        public int ClothingModelsChecked { get; set; }
        public int LegsAnalyzed { get; set; }
        public string Preset { get; set; }
        public bool AnalyzeOnly { get; set; }
        public List<FileReport> Files { get; } = new List<FileReport>();
        public List<Issue> GlobalIssues { get; } = new List<Issue>();

        public int FilesScanned => Files.Count;
        public int FilesChanged => Files.Count(f => f.Changed);
        public int FilesFailed => Files.Count(f => f.Failed);

        public long PhysicalBefore => Files.Where(f => f.Before != null).Sum(f => f.Before.PhysicalBytes);
        public long PhysicalAfter => Files.Where(f => f.Before != null).Sum(f => (f.After ?? f.Before).PhysicalBytes);
        public long VirtualBefore => Files.Where(f => f.Before != null).Sum(f => f.Before.VirtualBytes);
        public long VirtualAfter => Files.Where(f => f.Before != null).Sum(f => (f.After ?? f.Before).VirtualBytes);
        public long DiskBefore => Files.Where(f => f.Before != null).Sum(f => f.Before.FileSize);
        public long DiskAfter => Files.Where(f => f.Before != null).Sum(f => (f.After ?? f.Before).FileSize);

        public IEnumerable<Issue> AllIssues => GlobalIssues.Concat(Files.SelectMany(f => f.Issues));

        public int CountIssues(IssueSeverity sev) => AllIssues.Count(i => i.Severity == sev);
    }
}
