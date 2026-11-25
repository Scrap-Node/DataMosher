namespace DataMosher.Core.Tests;

public class FfmpegRunnerTests
{
    [Fact]
    public void Resolve_Falls_Back_To_Path_When_No_Embedded_Copy_Exists()
    {
        // Dossier garanti sans "ffmpeg-bin/" — force le repli sur le PATH
        // (le scénario dev, celui de tous ces tests via AviFixtures).
        string emptyDir = Directory.CreateTempSubdirectory("datamosher-noembed-").FullName;

        var runner = FfmpegRunner.Resolve(emptyDir);

        Assert.NotNull(runner);
    }

    [Fact]
    public void Resolve_Throws_When_Neither_Embedded_Nor_Path_Has_It()
    {
        string emptyDir = Directory.CreateTempSubdirectory("datamosher-noembed-").FullName;
        string originalPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        try
        {
            Environment.SetEnvironmentVariable("PATH", emptyDir); // un dossier vide, garanti sans ffmpeg
            Assert.Throws<FileNotFoundException>(() => FfmpegRunner.Resolve(emptyDir));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }

    [Fact]
    public async Task Resolve_Prefers_An_Embedded_Copy_Over_The_Path()
    {
        if (OperatingSystem.IsWindows()) return; // script shell : scénario Unix seulement

        string appDir = Directory.CreateTempSubdirectory("datamosher-embed-").FullName;
        string ffmpegBin = Path.Combine(appDir, "ffmpeg-bin");
        Directory.CreateDirectory(ffmpegBin);

        // Un "ffmpeg" bidon qui écrit un marqueur reconnaissable sur stdout
        // au lieu du vrai binaire : suffit à prouver LEQUEL a été invoqué.
        string marker = "EMBARQUE-" + Guid.NewGuid().ToString("N");
        WriteFakeExecutable(Path.Combine(ffmpegBin, "ffmpeg"), marker);
        WriteFakeExecutable(Path.Combine(ffmpegBin, "ffprobe"), marker);

        var runner = FfmpegRunner.Resolve(appDir);
        var result = await runner.RunFfmpegAsync(["-version"]);

        Assert.Contains(marker, result.StandardOutput);
    }

    [Fact]
    public async Task RunFfmpegAsync_Reports_A_NonZero_Exit_Code_On_Bad_Input()
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);

        var result = await runner.RunFfmpegAsync(["-y", "-i", "/chemin/qui/n_existe/pas.avi", "-f", "null", "-"]);

        Assert.False(result.Success);
        Assert.NotEqual(0, result.ExitCode);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void WriteFakeExecutable(string path, string marker)
    {
        File.WriteAllText(path, $"#!/bin/sh\necho \"{marker}\"\n");
        File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    /// <summary>
    /// Annulé pendant que ffmpeg tourne : ffmpeg est tué, et l'annulation ne
    /// rend la main qu'une fois le processus sorti. Sous Windows, il tiendrait
    /// sinon encore ses fichiers quand l'appelant supprime leur dossier.
    /// </summary>
    [Fact]
    public async Task Cancelling_A_Running_Ffmpeg_Returns_Once_It_Has_Exited()
    {
        var runner = FfmpegRunner.Resolve(Path.GetTempPath());
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Started = pid => started.TrySetResult(pid);
        using var cts = new CancellationTokenSource();

        // dix minutes de mire à décoder pour rien : il tourne encore quand on l'annule
        var run = runner.RunFfmpegAsync(
            ["-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=600", "-f", "null", "-"],
            cts.Token);
        int pid = await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(200);
        Assert.False(run.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.False(IsRunning(pid), $"ffmpeg ({pid}) tourne encore après l'annulation");
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
