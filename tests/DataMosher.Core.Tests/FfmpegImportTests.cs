using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

public class FfmpegImportTests
{
    [Fact]
    public async Task ImportAsync_Transcodes_An_Arbitrary_Source_Into_A_Parseable_Avi()
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);
        string source = WriteTemp(AviFixtures.GenerateMp4Source(frameCount: 20), "mp4");
        string output = TempPathFor("avi");

        try
        {
            await FfmpegImport.ImportAsync(runner, source, output, new ImportOptions { GopSize = 5 });

            using var buffer = FileBuffer.FromBytes("import.avi", File.ReadAllBytes(output));
            var frames = AviIndex.Parse(buffer);

            Assert.Equal(20, frames.Count);
            Assert.Contains(frames, f => f.IsKeyframe); // au moins une I-frame, cohérent avec GopSize=5
            Assert.Equal("", AviFixtures.DecodeErrors(buffer.Current.ReadAll()));
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    /// <summary>
    /// Une source à cadence variable, ou un AVI à B-frames, a des trous dans
    /// ses timestamps. ffmpeg les comblait par des chunks vides, qu'AviIndex
    /// refusait (« aucun en-tête VOP ») : l'import échouait. Chaque trou est
    /// maintenant une vraie frame. La source à cadence variable garde sa
    /// durée (3 s, 30 frames à 10 im/s) ; l'AVI à B-frames garde ses
    /// 20 frames, sans copie de la première en tête.
    /// </summary>
    [Theory]
    [InlineData("cadence variable", 30)]
    [InlineData("AVI à B-frames", 20)]
    public async Task ImportAsync_Fills_Timestamp_Gaps_With_Real_Frames(string kind, int expectedFrames)
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);
        string source = kind == "cadence variable"
            ? WriteTemp(AviFixtures.GenerateVfrMp4Source(seconds: 3), "mp4")
            : WriteTemp(AviFixtures.GenerateAviWithBFrames(frameCount: 20), "avi");
        string output = TempPathFor("avi");

        try
        {
            await FfmpegImport.ImportAsync(runner, source, output, new ImportOptions { GopSize = 5 });

            using var buffer = FileBuffer.FromBytes("import.avi", File.ReadAllBytes(output));
            var frames = AviIndex.Parse(buffer);

            Assert.Equal(expectedFrames, frames.Count);
            Assert.DoesNotContain(frames, f => f.Length == 0);
            // chaque chunk se décode en une frame
            var decoded = AviFixtures.Decode(buffer.Current.ReadAll());
            Assert.True(decoded.Clean, decoded.Stderr);
            Assert.Equal(frames.Count, decoded.DecodedFrames);
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    /// <summary>
    /// Une vidéo qui démarre après l'audio (0,5 s ici) commence à 0 une fois
    /// importée : l'audio part, et la cadence constante ne comble pas ce
    /// début par des copies figées de la première frame.
    /// </summary>
    [Fact]
    public async Task ImportAsync_Starts_A_Late_Video_At_Its_First_Frame()
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);
        string source = WriteTemp(AviFixtures.GenerateMp4WithLateVideo(seconds: 3, delay: 0.5), "mp4");
        string output = TempPathFor("avi");

        try
        {
            await FfmpegImport.ImportAsync(runner, source, output, new ImportOptions { GopSize = 5 });

            using var buffer = FileBuffer.FromBytes("import.avi", File.ReadAllBytes(output));
            Assert.Equal(30, AviIndex.Parse(buffer).Count);
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    /// <summary>
    /// Une source à cadence constante donne exactement l'AVI d'avant le
    /// passage à <c>-fps_mode cfr</c> : mêmes octets, donc mêmes passes.
    /// </summary>
    [Fact]
    public async Task ImportAsync_Gives_The_Same_Avi_As_Before_For_A_Constant_Frame_Rate_Source()
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);
        string source = WriteTemp(AviFixtures.GenerateMp4Source(frameCount: 30), "mp4");
        string output = TempPathFor("avi");
        string before = TempPathFor("avi");

        try
        {
            await FfmpegImport.ImportAsync(runner, source, output, new ImportOptions { GopSize = 7 });

            // les arguments de l'import avant ce correctif
            var result = await runner.RunFfmpegAsync(
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", source,
                "-c:v", "mpeg4", "-vtag", "XVID", "-g", "7", "-qscale:v", "5",
                "-an",
                before,
            ]);
            Assert.True(result.Success, result.StandardError);

            Assert.Equal(File.ReadAllBytes(before), File.ReadAllBytes(output));
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
            File.Delete(before);
        }
    }

    [Fact]
    public async Task ImportAsync_Throws_With_Ffmpegs_Own_Error_On_A_Bad_Source()
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);
        string badSource = TempPathFor("mp4");
        File.WriteAllText(badSource, "ceci n'est pas une vidéo");
        string output = TempPathFor("avi");

        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => FfmpegImport.ImportAsync(runner, badSource, output, new ImportOptions()));
            Assert.Contains("transcodage", ex.Message);
        }
        finally
        {
            File.Delete(badSource);
        }
    }

    private static string WriteTemp(byte[] bytes, string extension)
    {
        string path = TempPathFor(extension);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string TempPathFor(string extension) =>
        Path.Combine(Path.GetTempPath(), $"datamosher-import-{Guid.NewGuid():N}.{extension}");
}
