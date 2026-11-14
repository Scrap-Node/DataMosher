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
