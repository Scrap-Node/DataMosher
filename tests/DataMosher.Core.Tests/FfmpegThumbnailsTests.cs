namespace DataMosher.Core.Tests;

public class FfmpegThumbnailsTests
{
    [Fact]
    public async Task ExtractFrameAsync_Writes_A_Valid_Jpeg_File()
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);
        string source = Path.Combine(Path.GetTempPath(), $"datamosher-thumb-src-{Guid.NewGuid():N}.avi");
        File.WriteAllBytes(source, AviFixtures.Generate(frameCount: 20, gopSize: 5));
        string output = Path.Combine(Path.GetTempPath(), $"datamosher-thumb-{Guid.NewGuid():N}.jpg");

        try
        {
            await FfmpegThumbnails.ExtractFrameAsync(runner, source, timestamp: 1.0, output);

            var bytes = await File.ReadAllBytesAsync(output);
            Assert.True(bytes.Length > 0);
            Assert.Equal(0xFF, bytes[0]);
            Assert.Equal(0xD8, bytes[1]); // en-tête JPEG (SOI)
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    [Fact]
    public async Task ExtractFrameAsync_Creates_Missing_Output_Directories()
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);
        string source = Path.Combine(Path.GetTempPath(), $"datamosher-thumb-src-{Guid.NewGuid():N}.avi");
        File.WriteAllBytes(source, AviFixtures.Generate(frameCount: 20, gopSize: 5));
        string nestedDir = Path.Combine(Path.GetTempPath(), $"datamosher-thumb-dir-{Guid.NewGuid():N}", "nested");
        string output = Path.Combine(nestedDir, "thumb.jpg");

        try
        {
            await FfmpegThumbnails.ExtractFrameAsync(runner, source, timestamp: 0.5, output);
            Assert.True(File.Exists(output));
        }
        finally
        {
            File.Delete(source);
            if (Directory.Exists(Path.GetDirectoryName(nestedDir)))
                Directory.Delete(Path.GetDirectoryName(nestedDir)!, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractFrameByIndexAsync_Extracts_Distinct_Frames_At_Different_Indices()
    {
        var runner = FfmpegRunner.Resolve(Directory.CreateTempSubdirectory("datamosher-noembed-").FullName);
        string source = Path.Combine(Path.GetTempPath(), $"datamosher-thumb-src-{Guid.NewGuid():N}.avi");
        File.WriteAllBytes(source, AviFixtures.Generate(frameCount: 20, gopSize: 5));
        string outputA = Path.Combine(Path.GetTempPath(), $"datamosher-thumb-a-{Guid.NewGuid():N}.jpg");
        string outputB = Path.Combine(Path.GetTempPath(), $"datamosher-thumb-b-{Guid.NewGuid():N}.jpg");

        try
        {
            await FfmpegThumbnails.ExtractFrameByIndexAsync(runner, source, frameIndex: 0, outputA);
            await FfmpegThumbnails.ExtractFrameByIndexAsync(runner, source, frameIndex: 10, outputB);

            var bytesA = await File.ReadAllBytesAsync(outputA);
            var bytesB = await File.ReadAllBytesAsync(outputB);
            Assert.Equal(0xFF, bytesA[0]);
            Assert.Equal(0xD8, bytesA[1]);
            // testsrc change visiblement avec le temps : deux indices très
            // éloignés doivent produire des JPEG différents, pas juste "un
            // fichier existe" — sinon un bug qui extrairait toujours la
            // même frame (ex. "-frames:v 1" sans le bon filtre) passerait
            // inaperçu.
            Assert.NotEqual(bytesA, bytesB);
        }
        finally
        {
            File.Delete(source);
            File.Delete(outputA);
            File.Delete(outputB);
        }
    }
}
