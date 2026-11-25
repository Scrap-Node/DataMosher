using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

public class FfmpegThumbnailsTests
{
    private static readonly FfmpegRunner Runner = FfmpegRunner.Resolve(Path.GetTempPath());

    // ---- se positionner sur l'I-frame précédente : les octets d'un décodage depuis le début ----

    /// <summary>Des AVI à positionner, et les frames à y comparer.</summary>
    public static TheoryData<string> SeekFixtures() => ["GOP de 5", "que des I-frames", "29,97 im/s, 30 000 frames"];

    private static (byte[] Bytes, int[] Frames) SeekFixture(string name) => name switch
    {
        "GOP de 5" => (AviFixtures.Generate(frameCount: 20, gopSize: 5), Enumerable.Range(0, 20).ToArray()),
        // deux I-frames de suite : un positionnement à une demi-frame tomberait, par arrondi, sur la suivante
        "que des I-frames" => (AviFixtures.Generate(frameCount: 20, gopSize: 1), Enumerable.Range(0, 20).ToArray()),
        // des frames lointaines, à une cadence que la microseconde d'avih n'écrit pas juste
        _ => (AviFixtures.GenerateAtRate(frameCount: 30_000, gopSize: 12, rate: "30000/1001"),
            [0, 1, 11, 12, 13, 15_000, 15_011, 29_987, 29_988, 29_999]),
    };

    [Theory]
    [MemberData(nameof(SeekFixtures))]
    public async Task ExtractFrameFromKeyframe_Gives_The_Jpeg_Of_A_Decode_From_The_Start(string name)
    {
        var (bytes, frames) = SeekFixture(name);
        string source = Path.Combine(Path.GetTempPath(), $"datamosher-seek-{Guid.NewGuid():N}.avi");
        string dir = Directory.CreateTempSubdirectory("datamosher-seek-").FullName;
        File.WriteAllBytes(source, bytes);
        try
        {
            using var buffer = FileBuffer.FromBytes("seek.avi", bytes);
            var index = AviIndex.Parse(buffer);
            var timeBase = AviIndex.ReadTiming(buffer).TimeBase;
            Assert.NotNull(timeBase);
            Assert.True(timeBase.CanSeek);

            foreach (int n in frames)
            {
                int keyframe = index.Take(n + 1).Last(f => f.IsKeyframe).Number;
                string expected = Path.Combine(dir, $"{n}-debut.jpg");
                string actual = Path.Combine(dir, $"{n}-iframe.jpg");
                await FfmpegThumbnails.ExtractFrameByIndexAsync(Runner, source, n, expected);
                await FfmpegThumbnails.ExtractFrameFromKeyframeAsync(Runner, source, n, keyframe, timeBase, actual);
                Assert.True(File.ReadAllBytes(expected).AsSpan().SequenceEqual(File.ReadAllBytes(actual)),
                    $"{name} : frame {n}, depuis l'I-frame {keyframe} : JPEG différent");
            }
        }
        finally
        {
            File.Delete(source);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ReadTiming_Reads_The_Exact_Time_Base_Of_The_Video_Stream()
    {
        using var ntsc = FileBuffer.FromBytes("ntsc.avi", AviFixtures.GenerateAtRate(frameCount: 10, gopSize: 5, rate: "30000/1001"));
        var timing = AviIndex.ReadTiming(ntsc);
        Assert.Equal(new AviTimeBase(1001, 30000, 0), timing.TimeBase);
        Assert.Equal(AviIndex.ReadFrameRate(ntsc), timing.FramesPerSecond);
        Assert.Equal(1001.0 / 30000 * 12.25, timing.TimeBase!.SecondsAt(12.25), 12);

        using var plain = FileBuffer.FromBytes("x.avi", AviFixtures.Generate());
        Assert.Equal(new AviTimeBase(1, 10, 0), AviIndex.ReadTiming(plain).TimeBase);
    }

    /// <summary>
    /// Un lot de frames d'un AVI moshé, en un seul décodage : les octets de
    /// chacune extraite seule. Au-delà de la fin, le lot s'arrête. Sans passe
    /// de destruction : ffmpeg décode un flux abîmé sur plusieurs fils, et sa
    /// dissimulation d'erreurs n'y rend pas toujours la même image, lot ou pas.
    /// </summary>
    [Fact]
    public async Task ExtractFramesByIndex_Gives_The_Jpegs_Of_One_By_One_Extraction()
    {
        using var buffer = FileBuffer.FromBytes("x.avi", AviFixtures.Generate(frameCount: 20, gopSize: 5));
        var script = new SequenceScript();
        script.Apply(new DeleteUnit(5));
        script.Apply(new RepeatUnit(7, 3));
        string moshed = Path.Combine(Path.GetTempPath(), $"datamosher-lot-{Guid.NewGuid():N}.avi");
        File.WriteAllBytes(moshed, AviRender.ToBytes(buffer, script));
        string dir = Directory.CreateTempSubdirectory("datamosher-lot-").FullName;
        try
        {
            Assert.Equal(12, await FfmpegThumbnails.ExtractFramesByIndexAsync(Runner, moshed, 3, 12, Path.Combine(dir, "lot")));
            for (int i = 3; i < 15; i++)
            {
                string one = Path.Combine(dir, $"{i}.jpg");
                await FfmpegThumbnails.ExtractFrameByIndexAsync(Runner, moshed, i, one);
                Assert.True(File.ReadAllBytes(one).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(dir, "lot", $"{i}.jpg"))),
                    $"frame {i} : JPEG différent");
            }

            // 21 frames de sortie : un lot qui déborde s'arrête à la dernière
            Assert.Equal(3, await FfmpegThumbnails.ExtractFramesByIndexAsync(Runner, moshed, 18, 12, Path.Combine(dir, "fin")));
        }
        finally
        {
            File.Delete(moshed);
            Directory.Delete(dir, recursive: true);
        }
    }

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
