using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AjdinOptimizer.Engine;
using AjdinOptimizer.Model;
using AjdinOptimizer.Report;
using AjdinOptimizer.Settings;
using AjdinOptimizer.Textures;
using AjdinOptimizer.Util;
using Microsoft.Win32;

namespace AjdinOptimizer.Gui
{
    public class IssueRow
    {
        public IssueSeverity Severity { get; set; }
        public string SeverityText { get; set; }
        public string Location { get; set; }
        public string Message { get; set; }
        public Brush TagBackground { get; set; }
        public Brush TagForeground { get; set; }
        public ImageSource Image { get; set; }
    }

    public class ChangeRow
    {
        public ChangedTexture C { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
    }

    public partial class MainWindow : Window
    {
        private OptimizerSettings settings = OptimizerSettings.FromPreset(OptimizerPreset.Balanced);
        private readonly ObservableCollection<string> log = new ObservableCollection<string>();
        private readonly List<IssueRow> allIssues = new List<IssueRow>();
        private CancellationTokenSource cts;
        private string lastReportPath;
        private bool outputEditedByUser;
        private bool suppressPreset;
        private RunReport lastReport;
        private TexturePreview curA, curB;
        private byte[] curDiff;

        private static readonly string ConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AjdinOptimizer", "last_settings.json");

        public MainWindow()
        {
            InitializeComponent();
            LogList.ItemsSource = log;
            OutputBox.TextChanged += (s, e) => { if (OutputBox.IsKeyboardFocused) outputEditedByUser = true; };

            try
            {
                if (File.Exists(ConfigPath))
                {
                    settings = OptimizerSettings.Load(ConfigPath);
                    suppressPreset = true;
                    PresetSafe.IsChecked = settings.Preset == OptimizerPreset.Safe;
                    PresetAggressive.IsChecked = settings.Preset == OptimizerPreset.Aggressive;
                    PresetBalanced.IsChecked = settings.Preset == OptimizerPreset.Balanced || settings.Preset == OptimizerPreset.Custom;
                    suppressPreset = false;
                }
            }
            catch { settings = OptimizerSettings.FromPreset(OptimizerPreset.Balanced); }

            DataContext = settings;
            var tc = TexconvBridge.Find(settings.TexconvPath);
            TexconvStatus.Text = tc.Available ? "texconv.exe: pronađen ✔" : "texconv.exe: nije pronađen (ugrađeni enkoder)";
            Closing += (s, e) => SaveLastSettings();
        }

        private void SaveLastSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                settings.Save(ConfigPath);
            }
            catch { }
        }

        // ------------------------------------------------------------------ navigation

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (PageOptimize == null) return; // during InitializeComponent
            PageOptimize.Visibility = NavOptimize.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageReport.Visibility = NavReport.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageAbout.Visibility = NavAbout.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PagePreview.Visibility = NavPreview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageMap.Visibility = NavMap.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Preset_Checked(object sender, RoutedEventArgs e)
        {
            if (suppressPreset || PresetSafe == null || PresetBalanced == null || PresetAggressive == null) return;
            var p = PresetSafe.IsChecked == true ? OptimizerPreset.Safe : PresetAggressive.IsChecked == true ? OptimizerPreset.Aggressive : OptimizerPreset.Balanced;
            var old = settings;
            settings = OptimizerSettings.FromPreset(p);
            // keep the user's module choices
            settings.OptimizeTextures = old.OptimizeTextures;
            settings.OptimizeGeometry = old.OptimizeGeometry;
            settings.OptimizeMaps = old.OptimizeMaps;
            settings.AnalyzeScripts = old.AnalyzeScripts;
            settings.InPlace = old.InPlace;
            settings.TexconvPath = old.TexconvPath;
            DataContext = settings;
        }

        // ------------------------------------------------------------------ folders

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var paths = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (paths == null || paths.Length == 0) return;
            InputBox.Text = paths[0];
            NavOptimize.IsChecked = true;
        }

        private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (outputEditedByUser || OutputBox == null) return;
            var p = InputBox.Text.Trim().Trim('"');
            if (p.Length == 0) { OutputBox.Text = ""; return; }
            try { OutputBox.Text = OptimizerEngine.DefaultOutputFor(p); } catch { }
        }

        private void BrowseInput_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Izaberi folder resursa (ili resources folder)" };
            if (dlg.ShowDialog(this) == true) InputBox.Text = dlg.FolderName;
        }

        private void BrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Izaberi izlazni folder" };
            if (dlg.ShowDialog(this) == true)
            {
                OutputBox.Text = dlg.FolderName;
                outputEditedByUser = true;
            }
        }

        // ------------------------------------------------------------------ run

        private void Analyze_Click(object sender, RoutedEventArgs e) => StartRun(analyzeOnly: true);
        private void Optimize_Click(object sender, RoutedEventArgs e) => StartRun(analyzeOnly: false);

        private void Stop_Click(object sender, RoutedEventArgs e)
        {
            cts?.Cancel();
            StatusText.Text = "Prekidam nakon trenutnih fajlova...";
        }

        private void SetBusy(bool busy)
        {
            AnalyzeButton.IsEnabled = !busy;
            OptimizeButton.IsEnabled = !busy;
            StopButton.IsEnabled = busy;
            PageSettings.IsEnabled = !busy;
        }

        private void AddLog(string line)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                log.Add(line);
                if (log.Count > 6000) log.RemoveAt(0);
                LogList.ScrollIntoView(line);
            }));
        }

        private async void StartRun(bool analyzeOnly)
        {
            var input = InputBox.Text.Trim().Trim('"');
            if (string.IsNullOrEmpty(input) || (!Directory.Exists(input) && !File.Exists(input)))
            {
                MessageBox.Show(this, "Izaberi postojeći folder ili fajl.", "Ajdin GTA Optimizer", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var output = OutputBox.Text.Trim().Trim('"');
            var run = settings.Clone();
            run.AnalyzeOnly = analyzeOnly;

            if (!analyzeOnly && run.InPlace)
            {
                var r = MessageBox.Show(this, "Originali će biti prepisani (backup ide u _ajdin_backup_* folder). Nastaviti?",
                    "Prepiši originale", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) return;
            }

            SaveLastSettings();
            log.Clear();
            SetBusy(true);
            Progress.Value = 0;
            StatusText.Text = analyzeOnly ? "Analiziram..." : "Optimizujem...";
            cts = new CancellationTokenSource();
            var token = cts.Token;

            RunReport report = null;
            string error = null;
            try
            {
                report = await Task.Run(() =>
                {
                    var engine = new OptimizerEngine(run);
                    engine.Log += AddLog;
                    engine.Progress += p => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Progress.Value = p.Percent;
                        StatusText.Text = $"{p.Done}/{p.Total}  {p.CurrentFile}";
                    }));
                    return engine.Run(input, output, token);
                }, token);
            }
            catch (OperationCanceledException) { error = "Prekinuto."; }
            catch (Exception ex) { error = ex.Message; }

            SetBusy(false);
            if (report == null)
            {
                StatusText.Text = error ?? "Greška.";
                AddLog("GREŠKA: " + error);
                return;
            }

            Progress.Value = 100;
            ShowReport(report, input, analyzeOnly, run);
        }

        private static string Pct(long before, long after)
        {
            if (before <= 0) return "";
            double p = 100.0 * (before - after) / before;
            return (p >= 0 ? "−" : "+") + Math.Abs(p).ToString("0.0") + "%";
        }

        private void ShowReport(RunReport r, string input, bool analyzeOnly, OptimizerSettings run)
        {
            StatPhysical.Text = Rsc7.Format(r.PhysicalBefore) + " → " + Rsc7.Format(r.PhysicalAfter);
            StatPhysicalPct.Text = Pct(r.PhysicalBefore, r.PhysicalAfter);
            StatVirtual.Text = Rsc7.Format(r.VirtualBefore) + " → " + Rsc7.Format(r.VirtualAfter);
            StatVirtualPct.Text = Pct(r.VirtualBefore, r.VirtualAfter);
            StatDisk.Text = Rsc7.Format(r.DiskBefore) + " → " + Rsc7.Format(r.DiskAfter);
            StatDiskPct.Text = Pct(r.DiskBefore, r.DiskAfter);
            int crit = r.CountIssues(IssueSeverity.Critical), warn = r.CountIssues(IssueSeverity.Warning);
            StatIssues.Text = $"{crit} kritično · {warn} upoz.";
            StatFiles.Text = $"{r.FilesChanged}/{r.FilesScanned} fajlova promijenjeno, {r.FilesFailed} grešaka";
            StatusText.Text = analyzeOnly ? "Analiza gotova." : "Optimizacija gotova.";

            // report files
            try
            {
                string dir = r.ReportDirectory;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AjdinOptimizer");
                Directory.CreateDirectory(dir);
                lastReportPath = Path.Combine(dir, "ajdin_optimizer_report.html");
                ReportWriter.WriteHtml(r, lastReportPath);
                ReportWriter.WriteJson(r, Path.ChangeExtension(lastReportPath, ".json"));
                OpenReportButton.IsEnabled = true;
                AddLog("Izvještaj: " + lastReportPath);
            }
            catch (Exception ex) { AddLog("Izvještaj nije sačuvan: " + ex.Message); }

            // issue list
            allIssues.Clear();
            foreach (var i in r.AllIssues.OrderByDescending(x => x.Severity).ThenBy(x => x.File))
            {
                allIssues.Add(new IssueRow
                {
                    Severity = i.Severity,
                    SeverityText = i.Severity == IssueSeverity.Critical ? "KRITIČNO" : i.Severity == IssueSeverity.Warning ? "UPOZORENJE" : "INFO",
                    Location = string.IsNullOrEmpty(i.File) ? "" : (i.Line > 0 ? i.File + ":" + i.Line : i.File),
                    Message = i.Message,
                    TagBackground = new SolidColorBrush(i.Severity == IssueSeverity.Critical ? Color.FromRgb(0x3D, 0x18, 0x20) : i.Severity == IssueSeverity.Warning ? Color.FromRgb(0x3D, 0x32, 0x18) : Color.FromRgb(0x24, 0x30, 0x4A)),
                    TagForeground = new SolidColorBrush(i.Severity == IssueSeverity.Critical ? Color.FromRgb(0xFF, 0x4D, 0x5E) : i.Severity == IssueSeverity.Warning ? Color.FromRgb(0xF5, 0xB9, 0x42) : Color.FromRgb(0x9F, 0xB8, 0xFF)),
                    Image = LoadImageFile(i.ImagePath),
                });
            }
            ReportSummary.Text = $"{r.FilesScanned} asseta · {crit} kritično · {warn} upozorenja · GPU {Rsc7.Format(r.PhysicalBefore)} → {Rsc7.Format(r.PhysicalAfter)}" +
                (r.ClothingModelsChecked > 0 ? $" · odjeća: {r.ClothingModelsChecked} modela, noge provjerene na {r.LegsAnalyzed}" : "");
            ApplyFilter();

            // before / after list
            lastReport = r;
            LoadChangeList();

            // heat map
            HotList.ItemsSource = r.HotSpots.ToList();
            MapSummary.Text = string.IsNullOrEmpty(r.HeatMapPath)
                ? "Nema mapa/MLO-a sa poznatim assetima u ovom folderu (ili je mapa isključena u postavkama)."
                : $"Mapa je napravljena: {r.HeatMapPath}" + (r.HotSpots.Count > 0 ? $"\nNajteže mjesto: {r.HotSpots[0]}" : "");
        }

        private void Filter_Checked(object sender, RoutedEventArgs e) => ApplyFilter();

        private void ApplyFilter()
        {
            if (IssueList == null) return;
            IEnumerable<IssueRow> q = allIssues;
            if (FilterCrit.IsChecked == true) q = q.Where(i => i.Severity == IssueSeverity.Critical);
            else if (FilterWarn.IsChecked == true) q = q.Where(i => i.Severity == IssueSeverity.Warning);
            else if (FilterInfo.IsChecked == true) q = q.Where(i => i.Severity == IssueSeverity.Info);
            IssueList.ItemsSource = q.ToList();
        }

        private void OpenReport_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(lastReportPath) || !File.Exists(lastReportPath)) return;
            try { Process.Start(new ProcessStartInfo(lastReportPath) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message); }
        }

        // ------------------------------------------------------------------ images

        private static ImageSource LoadImageFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        private static BitmapSource ToBitmap(byte[] bgra, int w, int h)
        {
            if (bgra == null || w <= 0 || h <= 0 || bgra.Length < w * h * 4) return null;
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
            bmp.Freeze();
            return bmp;
        }

        // ------------------------------------------------------------------ before / after

        private void LoadChangeList()
        {
            var list = PreviewService.GetChanges(lastReport);
            ChangeList.ItemsSource = list.Select(c => new ChangeRow
            {
                C = c,
                Title = c.Change.Name,
                Detail = $"{Path.GetFileName(c.RelativePath)} · {c.Change.Before} → {c.Change.After} · {Pct(c.Change.BytesBefore, c.Change.BytesAfter)}"
            }).ToList();
            PreviewHint.Text = list.Count == 0
                ? "Nema promijenjenih tekstura (ili je pokrenuta samo analiza)."
                : $"{list.Count} promijenjenih tekstura. Izaberi jednu - lijevo original, desno optimizovano (ista veličina prikaza).";
            curA = curB = null; curDiff = null;
            BeforeImage.Source = null; AfterImage.Source = null; PreviewInfo.Text = "";
        }

        private async void ChangeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(ChangeList.SelectedItem is ChangeRow row)) return;
            var c = row.C;
            PreviewInfo.Text = "Učitavam...";
            try
            {
                var res = await Task.Run(() =>
                {
                    var a = PreviewService.Load(c.OriginalFile, c.Change.Name);
                    var b = PreviewService.Load(c.OptimizedFile, c.Change.Name);
                    var d = PreviewService.Diff(a, b, out double p);
                    return (a, b, d, p);
                });
                if (ChangeList.SelectedItem != row) return;
                curA = res.a; curB = res.b; curDiff = res.d;
                ShowPreview();
                PreviewInfo.Text = $"{c.Change.Method} · {Rsc7.Format(c.Change.BytesBefore)} → {Rsc7.Format(c.Change.BytesAfter)}" +
                    (res.d != null ? $" · razlika prema originalu: {res.p:0.0} dB (iznad 40 dB se golim okom ne vidi)" : "") +
                    (curA?.Error != null ? " · " + curA.Error : "") + (curB?.Error != null ? " · " + curB.Error : "");
            }
            catch (Exception ex) { PreviewInfo.Text = "Greška: " + ex.Message; }
        }

        private void ShowPreview()
        {
            BeforeImage.Source = curA?.Bgra != null ? ToBitmap(curA.Bgra, curA.Width, curA.Height) : null;
            bool diff = DiffCheck.IsChecked == true && curDiff != null && curA != null;
            AfterImage.Source = diff ? ToBitmap(curDiff, curA.Width, curA.Height)
                                     : (curB?.Bgra != null ? ToBitmap(curB.Bgra, curB.Width, curB.Height) : null);
            BeforeLabel.Text = "ORIGINAL   " + (curA?.Description ?? curA?.Error ?? "");
            AfterLabel.Text = (diff ? "RAZLIKA (svijetlo = promjena)   " : "OPTIMIZOVANO   ") + (curB?.Description ?? curB?.Error ?? "");
            ApplyZoom();
        }

        private void ApplyZoom()
        {
            if (BeforeImage == null || AfterImage == null || ZoomSlider == null) return;
            double z = ZoomSlider.Value;
            int w = curA?.Width ?? curB?.Width ?? 512, h = curA?.Height ?? curB?.Height ?? 512;
            BeforeImage.Width = w * z; BeforeImage.Height = h * z;
            AfterImage.Width = w * z; AfterImage.Height = h * z;
            if (ZoomText != null) ZoomText.Text = $"{z * 100:0}%";
        }

        private void Zoom_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => ApplyZoom();

        private void Diff_Changed(object sender, RoutedEventArgs e)
        {
            if (BeforeImage != null) ShowPreview();
        }

        private void BeforeScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (AfterScroll == null) return;
            AfterScroll.ScrollToHorizontalOffset(e.HorizontalOffset);
            AfterScroll.ScrollToVerticalOffset(e.VerticalOffset);
        }

        private void RevertTexture_Click(object sender, RoutedEventArgs e)
        {
            if (!(ChangeList.SelectedItem is ChangeRow row)) return;
            if (PreviewService.RevertTexture(row.C, out string err))
            {
                PreviewInfo.Text = $"'{row.C.Change.Name}' vraćena na original u {row.C.OptimizedFile}.";
                ChangeList_SelectionChanged(ChangeList, null);
            }
            else MessageBox.Show(this, "Nije uspjelo: " + err, "Vrati teksturu", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void RevertFile_Click(object sender, RoutedEventArgs e)
        {
            if (!(ChangeList.SelectedItem is ChangeRow row)) return;
            var q = MessageBox.Show(this, $"Vratiti cijeli fajl {Path.GetFileName(row.C.RelativePath)} na original? Sve optimizacije u njemu se gube.",
                "Vrati fajl", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (q != MessageBoxResult.Yes) return;
            if (PreviewService.RevertFile(row.C, out string err))
            {
                PreviewInfo.Text = $"{row.C.RelativePath} vraćen na original.";
                ChangeList_SelectionChanged(ChangeList, null);
            }
            else MessageBox.Show(this, "Nije uspjelo: " + err, "Vrati fajl", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // ------------------------------------------------------------------ heat map

        private void OpenHeatMap_Click(object sender, RoutedEventArgs e)
        {
            var p = lastReport?.HeatMapPath;
            if (string.IsNullOrEmpty(p) || !File.Exists(p))
            {
                MessageBox.Show(this, "Mapa još nije napravljena - pokreni analizu ili optimizaciju nad folderom sa mapama/MLO-ima.", "Mapa opterećenja");
                return;
            }
            try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message); }
        }

        // ------------------------------------------------------------------ settings file

        private void SaveConfig_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "ajdin_optimizer_settings.json" };
            if (dlg.ShowDialog(this) == true)
            {
                settings.Preset = OptimizerPreset.Custom;
                settings.Save(dlg.FileName);
            }
        }

        private void LoadConfig_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
            if (dlg.ShowDialog(this) == true)
            {
                try
                {
                    settings = OptimizerSettings.Load(dlg.FileName);
                    DataContext = settings;
                }
                catch (Exception ex) { MessageBox.Show(this, "Ne mogu učitati: " + ex.Message); }
            }
        }

        // ------------------------------------------------------------------ self test

        private async void SelfTest_Click(object sender, RoutedEventArgs e)
        {
            NavOptimize.IsChecked = true;
            log.Clear();
            SetBusy(true);
            StatusText.Text = "Self-test...";
            bool ok = false;
            try { ok = await Task.Run(() => SelfTest.Run(AddLog)); }
            catch (Exception ex) { AddLog("GREŠKA: " + ex); }
            SetBusy(false);
            StatusText.Text = ok ? "Self-test prošao ✔" : "Self-test NIJE prošao - pogledaj log.";
        }
    }
}
