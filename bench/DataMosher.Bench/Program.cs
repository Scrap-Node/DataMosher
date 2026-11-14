using System.Globalization;
using System.Text;
using System.Text.Json;
using DataGlitchCore.Core;
using DataMosher.Bench;
using DataMosher.Core;
using DataMosher.Server;

// Banc de mesure de DataMosher (spec dataglitchcore-buffer, §13.3). Hors CI.
//
//   dotnet run -c Release -p:SkipWebBuild=true --project bench/DataMosher.Bench -- [options]
//
//   --data DIR         dossier des vidéos de banc, créées au besoin (défaut : $TMPDIR/dgc-bench)
//   --sizes 256,1024   tailles des AVI, en Mio ; 1024 vise le plus gros AVI sans OpenDML
//   --passes 1,10,20,30   points de mesure, en nombre de passes ; au-delà de 20, les plus anciennes fusionnent
//   --max-gb 9         empreinte au-delà de laquelle le banc s'arrête plutôt que de faire swapper
//   --label base       nom de la série de mesures
//   --out DIR          où écrire le compte rendu (défaut : bench/mesures)
//   --ceiling          vérifie aussi le plafond d'AviIndex sur un AVI de plus d'1 Gio (§2.3)

var options = new Options(args);
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

if (options.Get("scenario") is { } scenarioFile)
{
    var result = await Scenario.RunAsync(scenarioFile, options);
    await File.WriteAllTextAsync(options.Get("result")!, JsonSerializer.Serialize(result, Json.Options));
    return 0;
}

string data = options.Get("data") ?? Path.Combine(Path.GetTempPath(), "dgc-bench");
Directory.CreateDirectory(data);
int[] sizes = options.Ints("sizes", [256, 1024]);
int[] checkpoints = options.Ints("passes", [1, 10, 20, 30]);
double maxGb = options.Double("max-gb", 9);
string label = options.Get("label") ?? "mesure";

var report = new Report(label, Machine.Describe(), checkpoints, maxGb);
foreach (int size in sizes)
{
    string file = await Inputs.AviAsync(data, size);
    Console.Error.WriteLine($"[banc] {Path.GetFileName(file)} : {Units.Mb(new FileInfo(file).Length)}");
    var result = await Child.RunAsync<ScenarioResult>(
    [
        "--scenario", file, "--passes", string.Join(',', checkpoints), "--max-gb", maxGb.ToString(CultureInfo.InvariantCulture),
    ]);
    report.Add(result);
}
if (options.Has("ceiling")) report.Ceiling = await Inputs.CheckCeilingAsync(data);

string outDir = options.Get("out") ?? Path.Combine(AppContext.BaseDirectory, "../../../../mesures");
Directory.CreateDirectory(outDir);
string stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmm", CultureInfo.InvariantCulture);
string markdown = report.ToMarkdown();
await File.WriteAllTextAsync(Path.Combine(outDir, $"{stamp}-{label}.md"), markdown);
await File.WriteAllTextAsync(Path.Combine(outDir, $"{stamp}-{label}.json"), JsonSerializer.Serialize(report, Json.Options));
Console.WriteLine(markdown);
return 0;

/// <summary>Ce qu'on mesure à un nombre de passes donné.</summary>
internal sealed record Checkpoint(
    int Passes,
    MemorySample Memory,
    Timed? Export,
    string? ExportSkipped,
    Timed Undo,
    Timed Redo,
    long MergedPasses,
    long DiskBytes);

internal sealed record ScenarioResult(
    string File,
    long Bytes,
    int Frames,
    MemorySample Start,
    Timed Load,
    MemorySample Loaded,
    List<double> PassMs,
    List<Checkpoint> Checkpoints,
    Timed? Reset,
    string? Stopped,
    double LoadBefore,
    double LoadAfter);

/// <summary>Une vidéo, chargée comme à l'import, puis des passes par défaut, et à chaque point de mesure : mémoire, export, annuler, rétablir.</summary>
internal static class Scenario
{
    public static async Task<ScenarioResult> RunAsync(string file, Options options)
    {
        int[] checkpoints = options.Ints("passes", [1, 10, 20, 30]);
        long maxBytes = (long)(options.Double("max-gb", 9) * (1L << 30));
        long size = new FileInfo(file).Length;
        string work = Directory.CreateTempSubdirectory("dgc-bench-mosh-").FullName;
        try
        {
            double loadBefore = Machine.LoadAverage();
            var start = Measure.Settle();

            // comme l'import : le buffer, l'index des frames, la cadence
            FileBuffer buffer = null!;
            IReadOnlyList<VideoFrame> frames = null!;
            double fps = 0;
            var load = Measure.Run(() =>
            {
                // comme l'import : l'AVI converti, ouvert sur disque
                buffer = FileBuffer.Open(file, work);
                frames = AviIndex.Parse(buffer);
                fps = AviIndex.ReadFrameRate(buffer);
            });
            var runner = new FfmpegRunner("ffmpeg", "ffprobe"); // le banc n'extrait aucune image
            var session = new MoshSession("bench", work, Path.GetFileName(file), buffer, frames, file, 2000, fps, runner);
            var loaded = Measure.Settle();

            var passes = new List<double>();
            var points = new List<Checkpoint>();
            string? stopped = null;
            long exportPeak = 0;
            for (int i = 1; i <= checkpoints.Max(); i++)
            {
                if (Measure.Footprint() > maxBytes)
                {
                    stopped = $"arrêté avant la passe {i} : empreinte de {Units.Mb(Measure.Footprint())}, au-delà de la limite de {Units.Mb(maxBytes)}";
                    break;
                }

                // la passe par défaut : Xor, densité 15 %, blocs de 64 o, toutes les frames
                var pass = Measure.Run(() => session.Destroy(FrameScope.All, 0, new DestructionOptions { Seed = i }));
                passes.Add(pass.Ms);
                Console.Error.WriteLine($"[banc]   passe {i} : {Units.Ms(pass.Ms)}");
                if (!checkpoints.Contains(i)) continue;

                var memory = Measure.Settle();

                // l'export AVI : le rendu de mosh.avi, puis sa copie à l'endroit choisi
                Timed? export = null;
                string? skipped = null;
                long expected = Math.Max(exportPeak, size);
                if (memory.FootprintBytes + expected > maxBytes)
                {
                    skipped = $"sauté : {Units.Mb(memory.FootprintBytes)} + un pic attendu de {Units.Mb(expected)} dépasseraient la limite";
                }
                else
                {
                    string target = Path.Combine(work, "export.avi");
                    export = await Measure.RunAsync(async () =>
                    {
                        var job = await session.StartExportAsync(ExportFormat.Avi, target, CancellationToken.None);
                        if (job.State != ExportState.Done) throw new InvalidOperationException($"Export {job.State}");
                    });
                    exportPeak = Math.Max(exportPeak, export.PeakFootprintDeltaBytes);
                    session.DiscardExport();
                    File.Delete(target);
                    Measure.Settle();
                }

                // comme l'API : annuler ou rétablir, puis refaire les marques des frames touchées
                var undo = Measure.Run(() =>
                {
                    session.Journal.Undo();
                    session.RecomputeBent();
                });
                var redo = Measure.Run(() =>
                {
                    session.Journal.Redo();
                    session.RecomputeBent();
                });
                points.Add(new Checkpoint(i, memory, export, skipped, undo, redo, session.Journal.MergedPasses, session.Journal.DiskBytes));
                Console.Error.WriteLine($"[banc]   point {i} : tas {Units.Mb(memory.LiveBytes)}, empreinte {Units.Mb(memory.FootprintBytes)}");
            }

            var reset = Measure.Run(() =>
            {
                session.Journal.ResetAll();
                session.RecomputeBent();
            });
            return new ScenarioResult(file, size, frames.Count, start, load, loaded, passes, points, reset, stopped, loadBefore, Machine.LoadAverage());
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }
}

/// <summary>Les AVI du banc, fabriqués par ffmpeg avec les réglages de l'import (mpeg4/XVID, GOP 12, q5).</summary>
internal static class Inputs
{
    // Au-delà d'1 Gio de RIFF, ffmpeg passe en OpenDML (AVIX), qu'AviIndex refuse :
    // « 1 Gio » vise le plus gros AVI qui reste en dessous.
    private const long RiffLimit = 1L << 30;

    public static async Task<string> AviAsync(string dir, int mib)
    {
        string path = Path.Combine(dir, $"bench-{mib}.avi");
        if (File.Exists(path)) return path;

        long target = mib >= 1024 ? RiffLimit - 24 * Units.Mib : mib * Units.Mib;
        double perFrame = await BytesPerFrameAsync(dir);
        int frames = (int)(target / perFrame);
        while (true)
        {
            await EncodeAsync(path, frames);
            long length = new FileInfo(path).Length;
            if (length <= RiffLimit && length <= target + 8 * Units.Mib) break;
            frames = (int)(frames * 0.97);
        }
        return path;
    }

    /// <summary>
    /// Le plafond d'AviIndex sur un vrai fichier (spec §2.3) : un AVI de plus
    /// d'1 Gio, que ffmpeg écrit en OpenDML, est-il refusé, et avec quel message ?
    /// </summary>
    public static async Task<string> CheckCeilingAsync(string dir)
    {
        string path = Path.Combine(dir, "bench-over-1gib.avi");
        if (!File.Exists(path)) await EncodeAsync(path, (int)((RiffLimit + 64 * Units.Mib) / await BytesPerFrameAsync(dir)));
        long length = new FileInfo(path).Length;
        string work = Directory.CreateTempSubdirectory("dgc-bench-plafond-").FullName;
        try
        {
            using var buffer = FileBuffer.Open(path, work);
            var frames = AviIndex.Parse(buffer);
            return $"AVI de {Units.Mb(length)} accepté ({frames.Count} frames)";
        }
        catch (AviFormatException ex)
        {
            return $"AVI de {Units.Mb(length)} refusé : {ex.Message}";
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task<double> BytesPerFrameAsync(string dir)
    {
        string probe = Path.Combine(dir, "probe.avi");
        await EncodeAsync(probe, 100);
        double perFrame = new FileInfo(probe).Length / 100.0;
        File.Delete(probe);
        return perFrame;
    }

    private static async Task EncodeAsync(string path, int frames)
    {
        var runner = FfmpegRunner.Resolve(AppContext.BaseDirectory);
        var result = await runner.RunFfmpegAsync(
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=25",
            "-vf", "noise=alls=25:allf=t+u",
            "-frames:v", frames.ToString(CultureInfo.InvariantCulture),
            "-c:v", "mpeg4", "-vtag", "XVID", "-g", "12", "-qscale:v", "5", "-an",
            path,
        ]);
        if (!result.Success) throw new InvalidOperationException($"ffmpeg : {result.StandardError}");
    }
}

/// <summary>Le compte rendu, en Markdown, et sa version JSON.</summary>
internal sealed class Report(string label, Dictionary<string, string> machine, int[] checkpoints, double maxGb)
{
    public string Label { get; } = label;
    public Dictionary<string, string> Host { get; } = machine;
    public int[] CheckpointPasses { get; } = checkpoints;
    public double MaxGb { get; } = maxGb;
    public string Commit { get; } = Revision(".");
    public string CoreCommit { get; } = Revision("DataGlitchCore");
    public List<ScenarioResult> Scenarios { get; } = new();
    public string? Ceiling { get; set; }

    public void Add(ScenarioResult result) => Scenarios.Add(result);

    private static string Shell(string file, string args) => DataMosher.Bench.Machine.Shell(file, args).Trim();

    /// <summary>Le commit mesuré, signalé s'il porte des modifications non commitées.</summary>
    private static string Revision(string repo)
    {
        string commit = Shell("git", $"-C {repo} rev-parse --short HEAD");
        bool dirty = Shell("git", $"-C {repo} status --porcelain --untracked-files=no").Length > 0;
        return dirty ? commit + " (modifié)" : commit;
    }

    /// <summary>Les passes fusionnées à ce point (spec §7) ; la durée de la passe comprend sa fusion.</summary>
    private static string Merges(Checkpoint c, long bytes) =>
        c.MergedPasses == 0 ? "aucune" : $"{c.MergedPasses} passes fusionnées, disque {c.DiskBytes / (double)bytes:0.00} × le fichier";

    public string ToMarkdown()
    {
        var md = new StringBuilder();
        md.AppendLine($"# Banc DataMosher : {Label}");
        md.AppendLine();
        md.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm}, DataMosher {Commit}, DataGlitchCore {CoreCommit}. Limite d'empreinte : {MaxGb} Go.");
        md.AppendLine();
        foreach (var (key, value) in Host) md.AppendLine($"- **{key}** : {value}");
        md.AppendLine();
        md.AppendLine("Passe par défaut : Xor, densité 15 %, blocs de 64 o, toutes les frames, seed = numéro de la passe. " +
                      "Export : AVI, rendu de mosh.avi puis copie. Annuler et rétablir comprennent le recalcul des frames touchées. " +
                      "Tas : octets vivants après une collecte complète. Empreinte : `phys_footprint`.");
        foreach (var s in Scenarios)
        {
            md.AppendLine();
            md.AppendLine($"## {Path.GetFileName(s.File)} : {Units.Mb(s.Bytes)}, {s.Frames} frames");
            md.AppendLine();
            md.AppendLine($"- Chargement : {Units.Ms(s.Load.Ms)} ; tas {Units.Mb(s.Start.LiveBytes)} → {Units.Mb(s.Loaded.LiveBytes)}, " +
                          $"empreinte {Units.Mb(s.Start.FootprintBytes)} → {Units.Mb(s.Loaded.FootprintBytes)}");
            if (s.PassMs.Count > 0)
            {
                var sorted = s.PassMs.Order().ToList();
                md.AppendLine($"- Passes ({s.PassMs.Count}) : première {Units.Ms(s.PassMs[0])}, médiane {Units.Ms(sorted[sorted.Count / 2])}, " +
                              $"dernière {Units.Ms(s.PassMs[^1])}");
            }
            if (s.Reset is { } reset) md.AppendLine($"- Retour à l'original, en fin de série : {Units.Ms(reset.Ms)}");
            if (s.Stopped is { } stopped) md.AppendLine($"- **{stopped}**");
            md.AppendLine($"- Charge de la machine (moyenne sur une minute) : {s.LoadBefore:0.0} au début, {s.LoadAfter:0.0} à la fin, pour {Environment.ProcessorCount} cœurs");
            md.AppendLine();
            md.AppendLine("| Passes | Durée de la passe | Tas | Δ tas depuis le chargement | Empreinte | Export | Pic de l'export | Alloué par l'export | Annuler | Rétablir | Fusion |");
            md.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|");
            foreach (var c in s.Checkpoints)
            {
                string export = c.Export is { } e ? Units.Ms(e.Ms) : c.ExportSkipped ?? "—";
                string peak = c.Export is { } p ? Units.Mb(p.PeakFootprintDeltaBytes) : "—";
                string alloc = c.Export is { } a ? Units.Mb(a.AllocatedBytes) : "—";
                md.AppendLine($"| {c.Passes} | {Units.Ms(s.PassMs[c.Passes - 1])} | {Units.Mb(c.Memory.LiveBytes)} | " +
                              $"{Units.Mb(c.Memory.LiveBytes - s.Loaded.LiveBytes)} | {Units.Mb(c.Memory.FootprintBytes)} | {export} | {peak} | {alloc} | " +
                              $"{Units.Ms(c.Undo.Ms)} | {Units.Ms(c.Redo.Ms)} | {Merges(c, s.Bytes)} |");
            }
        }
        if (Ceiling is not null)
        {
            md.AppendLine();
            md.AppendLine($"Plafond d'AviIndex (§2.3) : {Ceiling.TrimEnd('.')}.");
        }
        return md.ToString();
    }
}
