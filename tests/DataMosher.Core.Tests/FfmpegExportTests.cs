using System.Globalization;
using System.Runtime.InteropServices;

namespace DataMosher.Core.Tests;

public sealed class FfmpegExportTests : IDisposable
{
    // Comme AviFixtures : pas de "ffmpeg-bin/" dans le dossier temporaire, donc le ffmpeg du PATH
    private static readonly FfmpegRunner Runner = FfmpegRunner.Resolve(Path.GetTempPath());

    private readonly string _dir = Directory.CreateTempSubdirectory("datamosher-export-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // ---------- réglages ----------

    [Theory]
    [InlineData("frame=42", 42)]
    [InlineData("frame=0", 0)]
    [InlineData("fps=25.0", null)]
    [InlineData("progress=end", null)]
    [InlineData("frame=", null)]
    public void ParseProgressFrame_ReadsOnlyTheFrameLine(string line, int? expected) =>
        Assert.Equal(expected, FfmpegExport.ParseProgressFrame(line));

    [Fact]
    public void Bitrate_GrowsWithThePicture_WithinBounds()
    {
        Assert.Equal(2_000_000, FfmpegExport.Bitrate(160, 120, 25));
        Assert.Equal(12_441_600, FfmpegExport.Bitrate(1920, 1080, 30));
        Assert.Equal(60_000_000, FfmpegExport.Bitrate(7680, 4320, 60));
        // débit inconnu : 25 im/s
        Assert.Equal(FfmpegExport.Bitrate(1920, 1080, 25), FfmpegExport.Bitrate(1920, 1080, 0));
    }

    [Fact]
    public void Encoders_NeverIncludeAGplOne_AndEndWithTheNativeMpeg4()
    {
        var encoders = FfmpegExport.Mp4Encoders();
        Assert.Equal("mpeg4", encoders[^1]);
        Assert.DoesNotContain(encoders, e => e.StartsWith("libx26", StringComparison.Ordinal));
    }

    [Fact]
    public void Arguments_ForceTheMp4Container_ForATemporaryOutput()
    {
        var args = FfmpegExport.Arguments("mpeg4", "in.avi", "out.tmp", 2_000_000);
        Assert.Equal(["-f", "mp4", "out.tmp"], args[^3..]);
        Assert.Contains("+faststart", args);
    }

    // ---------- encodage ----------

    [Fact]
    public async Task ToMp4_GivesOneImagePerFrame_AndReportsProgressUpToTheEnd()
    {
        string input = await FixtureAsync(frameCount: 30);
        string output = Path.Combine(_dir, "sortie.mp4");
        var reports = new List<double>();

        string encoder = await FfmpegExport.ToMp4Async(Runner, input, output, totalFrames: 30, fps: 10, new SyncProgress(reports.Add));

        Assert.Contains(encoder, FfmpegExport.Mp4Encoders());
        Assert.Equal((encoder == "mpeg4" ? "mpeg4" : "h264", 30), await ProbeAsync(Runner, output));
        Assert.Equal(1, reports[^1]);
        Assert.Equal(reports.Order(), reports);
    }

    [Fact]
    public async Task ToMp4_EvensOddDimensions()
    {
        string input = await FixtureAsync(frameCount: 10, width: 161, height: 121);
        string output = Path.Combine(_dir, "sortie.mp4");

        await FfmpegExport.ToMp4Async(Runner, input, output, totalFrames: 10, fps: 10);

        var size = await Runner.RunFfprobeAsync(
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=s=x:p=0", output]);
        Assert.Equal("160x120", size.StandardOutput.Trim());
    }

    [Fact]
    public async Task ToMp4_FallsBackToTheNextEncoder()
    {
        string input = await FixtureAsync(frameCount: 10);
        string output = Path.Combine(_dir, "sortie.mp4");

        string encoder = await FfmpegExport.ToMp4Async(
            Runner, input, output, 10, 10, ["encodeur_absent", "mpeg4"], progress: null, CancellationToken.None);

        Assert.Equal("mpeg4", encoder);
        Assert.Equal(("mpeg4", 10), await ProbeAsync(Runner, output));
    }

    [Fact]
    public async Task ToMp4_SaysWhyWhenNoEncoderWorks()
    {
        string input = await FixtureAsync(frameCount: 10);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => FfmpegExport.ToMp4Async(
            Runner, input, Path.Combine(_dir, "sortie.mp4"), 10, 10, ["absent_a", "absent_b"], null, CancellationToken.None));

        Assert.Contains("absent_a (code", error.Message);
        Assert.Contains("absent_b (code", error.Message);
    }

    [Fact]
    public async Task Cancelling_StopsFfmpeg()
    {
        // Une source sans fin, lue en temps réel : seul l'arrêt du process fait cesser l'écriture.
        string output = Path.Combine(_dir, "sans-fin.ts");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner.RunFfmpegAsync(
            ["-y", "-loglevel", "error", "-re", "-f", "lavfi", "-i", "testsrc=size=160x120:rate=25",
             "-flush_packets", "1", "-f", "mpegts", output],
            _ => { }, cts.Token));

        await Task.Delay(300);
        long size = new FileInfo(output).Length;
        await Task.Delay(700);
        Assert.Equal(size, new FileInfo(output).Length);
    }

    /// <summary>
    /// Le ffmpeg embarqué, celui que l'app publiée utilise vraiment, quand
    /// fetch-ffmpeg.sh l'a posé pour cette machine. Sur macOS, il doit encoder
    /// en H.264 par VideoToolbox : sinon, il date d'avant --enable-videotoolbox.
    /// </summary>
    [Fact]
    public async Task EmbeddedFfmpeg_EncodesTheMp4()
    {
        if (EmbeddedRunner() is not { } embedded) return;
        string input = await FixtureAsync(frameCount: 10);
        string output = Path.Combine(_dir, "sortie.mp4");

        string encoder = await FfmpegExport.ToMp4Async(embedded, input, output, 10, 10);

        if (OperatingSystem.IsMacOS())
            Assert.True(encoder == "h264_videotoolbox", "Le ffmpeg embarqué n'a pas VideoToolbox : relancer tools/ffmpeg/fetch-ffmpeg.sh.");
        Assert.Equal(10, (await ProbeAsync(embedded, output)).Frames);
    }

    // ---------- outils ----------

    private async Task<string> FixtureAsync(int frameCount, int width = 160, int height = 120)
    {
        string path = Path.Combine(_dir, $"source-{frameCount}-{width}x{height}.avi");
        await File.WriteAllBytesAsync(path, AviFixtures.Generate(frameCount: frameCount, gopSize: 5, width: width, height: height));
        return path;
    }

    private static async Task<(string Codec, int Frames)> ProbeAsync(FfmpegRunner runner, string path)
    {
        var result = await runner.RunFfprobeAsync(
        [
            "-v", "error", "-select_streams", "v:0", "-count_frames",
            "-show_entries", "stream=codec_name,nb_read_frames", "-of", "csv=p=0",
            path,
        ]);
        Assert.True(result.Success, result.StandardError);
        var parts = result.StandardOutput.Trim().Split(',');
        return (parts[0], int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    /// <summary>tools/ffmpeg/&lt;rid&gt;/, en remontant depuis le dossier des tests ; null s'il n'y est pas.</summary>
    private static FfmpegRunner? EmbeddedRunner()
    {
        string exe = OperatingSystem.IsWindows() ? ".exe" : "";
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string bin = Path.Combine(dir.FullName, "tools", "ffmpeg", RuntimeInformation.RuntimeIdentifier);
            string ffmpeg = Path.Combine(bin, "ffmpeg" + exe), ffprobe = Path.Combine(bin, "ffprobe" + exe);
            if (File.Exists(ffmpeg) && File.Exists(ffprobe)) return new FfmpegRunner(ffmpeg, ffprobe);
        }
        return null;
    }

    /// <summary>Progress&lt;T&gt; poste sur le contexte de synchronisation : ici, on veut les valeurs dans l'ordre.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
