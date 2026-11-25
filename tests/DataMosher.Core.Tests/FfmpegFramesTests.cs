using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

public class FfmpegFramesTests
{
    // Même Resolve que AviFixtures : Path.GetTempPath() comme dossier d'app
    // garantit qu'aucun "ffmpeg-bin/" n'existe à sa racine, donc Resolve
    // retombe systématiquement sur le ffmpeg du système (PATH).
    private static readonly FfmpegRunner Runner = FfmpegRunner.Resolve(Path.GetTempPath());

    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"datamosher-frames-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Une fenêtre de la source décodée depuis l'I-frame qui la précède : les
    /// mêmes fichiers, aux mêmes octets, qu'une extraction de toute la vidéo,
    /// comme la lecture le faisait. Y compris quand deux I-frames se suivent.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(1)]
    public async Task ExtractRangeFromKeyframe_Gives_The_Files_Of_A_Full_Extraction(int gop)
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: gop);
        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string full = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, bytes);
            using var buffer = FileBuffer.FromBytes("x.avi", bytes);
            var frames = AviIndex.Parse(buffer);
            var timeBase = AviIndex.ReadTiming(buffer).TimeBase!;
            Assert.Equal(20, await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, full));

            foreach (var (first, end) in new[] { (0, 20), (3, 9), (7, 13), (15, 20), (19, 20) })
            {
                int keyframe = frames.Take(first + 1).Last(f => f.IsKeyframe).Number;
                string window = TempDir();
                try
                {
                    int written = await FfmpegFrames.ExtractRangeFromKeyframeAsync(
                        Runner, sourcePath, window, first, end, keyframe, timeBase);
                    Assert.Equal(end - first, written);
                    for (int i = first; i < end; i++)
                    {
                        Assert.True(File.ReadAllBytes(Path.Combine(full, $"{i}.jpg")).AsSpan()
                                .SequenceEqual(File.ReadAllBytes(Path.Combine(window, $"{i}.jpg"))),
                            $"GOP {gop}, fenêtre [{first}, {end}) depuis l'I-frame {keyframe} : frame {i} différente");
                    }
                }
                finally
                {
                    Directory.Delete(window, recursive: true);
                }
            }
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(full, recursive: true);
        }
    }

    /// <summary>
    /// Une fenêtre décodée depuis le début (le clip moshé d'une longue
    /// vidéo) s'arrête à sa dernière frame : mêmes fichiers, mêmes octets
    /// qu'une extraction complète, première et dernière frame de la fenêtre
    /// comprises, et jusqu'à la fin du fichier.
    /// </summary>
    [Fact]
    public async Task ExtractAll_With_A_Range_Gives_The_Files_Of_A_Full_Extraction()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string full = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, bytes);
            Assert.Equal(20, await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, full));
            foreach (var (first, end) in new[] { (0, 1), (4, 11), (12, 20), (19, 20) })
            {
                string window = TempDir();
                try
                {
                    Assert.Equal(end - first, await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, window, rangeStart: first, rangeEndExclusive: end));
                    for (int i = first; i < end; i++)
                    {
                        Assert.True(File.ReadAllBytes(Path.Combine(full, $"{i}.jpg")).AsSpan()
                                .SequenceEqual(File.ReadAllBytes(Path.Combine(window, $"{i}.jpg"))),
                            $"fenêtre [{first}, {end}) : frame {i} différente");
                    }
                }
                finally
                {
                    Directory.Delete(window, recursive: true);
                }
            }
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(full, recursive: true);
        }
    }

    /// <summary>Loin dans une vidéo à 29,97 im/s : la fenêtre d'une lecture, sans décoder ce qui précède.</summary>
    [Fact]
    public async Task ExtractRangeFromKeyframe_Finds_A_Far_Window_At_29_97_Frames_Per_Second()
    {
        var bytes = AviFixtures.GenerateAtRate(frameCount: 30_000, gopSize: 12, rate: "30000/1001");
        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string fromStart = TempDir();
        string fromKeyframe = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, bytes);
            using var buffer = FileBuffer.FromBytes("x.avi", bytes);
            var timeBase = AviIndex.ReadTiming(buffer).TimeBase!;

            await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, fromStart, rangeStart: 29_980, rangeEndExclusive: 30_000);
            Assert.Equal(20, await FfmpegFrames.ExtractRangeFromKeyframeAsync(
                Runner, sourcePath, fromKeyframe, 29_980, 30_000, keyframeIndex: 29_976, timeBase));
            for (int i = 29_980; i < 30_000; i++)
            {
                Assert.True(File.ReadAllBytes(Path.Combine(fromStart, $"{i}.jpg")).AsSpan()
                    .SequenceEqual(File.ReadAllBytes(Path.Combine(fromKeyframe, $"{i}.jpg"))), $"frame {i} différente");
            }
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(fromStart, recursive: true);
            Directory.Delete(fromKeyframe, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractAll_Emits_Exactly_One_Jpeg_Per_Decoded_Frame()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string outDir = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, bytes);

            int written = await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, outDir);

            var report = AviFixtures.Decode(bytes);
            Assert.Equal(report.DecodedFrames, written);
            Assert.Equal(20, written);
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractAll_Keeps_The_Count_On_A_Bent_Buffer()
    {
        // La destruction d'octets ne doit ni faire perdre ni faire dupliquer
        // de frame au décodage — seulement l'endommager visuellement (voir
        // AviRegionsTests, qui couvre déjà l'oracle "ErrorLines > 0" ; ici on
        // vérifie juste que ça n'affecte pas LE COMPTE que la lecture affiche.
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);
        var mask = AviRegions.Build(frames, FrameScope.All);
        var opts = new DestructionOptions { Seed = 1, Density = 1.0, BlockSize = 8, Operator = DestructionOperator.Fixed, FixedValue = 0xFF };
        new OperationJournal(buffer).Apply(DestructionEngine.BuildBatch(buffer, opts, mask));

        var rendered = AviRender.ToBytes(buffer, new SequenceScript());
        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string outDir = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, rendered);

            int written = await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, outDir);

            Assert.Equal(20, written);
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractAll_Matches_The_Output_Count_After_Montage_Edits()
    {
        // Le pivot de la synchro A/B côté UI : le nombre de JPEG émis pour le
        // rendu moshé doit coller EXACTEMENT au nombre d'entrées que
        // MoshSequence.Expand annonce pour ce même script — sinon l'écran
        // Original et la tête de lecture finiraient par pointer sur la
        // mauvaise frame en fin de clip.
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);

        var script = new SequenceScript();
        script.Apply(new DeleteUnit(5));
        script.Apply(new RepeatUnit(7, 4));
        script.Apply(new InsertUnits(2, 12, 3, 2, SkipKeyUnits: false)); // un collage, I-frame 15 non comprise

        var rendered = AviRender.ToBytes(buffer, script);
        var mapped = MoshSequence.Expand(frames, script);

        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string outDir = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, rendered);

            int written = await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, outDir);

            Assert.Equal(mapped.Count, written);
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractAll_Writes_Real_Jpegs()
    {
        // Sans ce test, N fichiers vides (ou tronqués par une extraction
        // interrompue) passeraient les trois tests ci-dessus, qui ne
        // comptent que des fichiers — jamais leur contenu.
        var bytes = AviFixtures.Generate(frameCount: 6, gopSize: 3);
        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string outDir = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, bytes);
            int written = await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, outDir);

            Assert.True(written > 0);
            for (int i = 0; i < written; i++)
            {
                string path = Path.Combine(outDir, $"{i}.jpg");
                Assert.True(File.Exists(path), $"{path} manquant — nommage 0-based non-paddé attendu");
                byte[] head = await File.ReadAllBytesAsync(path);
                Assert.True(head.Length > 4, $"{path} est vide ou tronqué");
                Assert.Equal(0xFF, head[0]);
                Assert.Equal(0xD8, head[1]); // marqueur SOI JPEG
            }
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractAll_With_A_Range_Writes_Only_That_Windows_Files_Named_By_Absolute_Index()
    {
        // Le garde-fou volume (plan §7) : extraire seulement une fenêtre
        // autour de la tête de lecture sur un clip trop long. Les noms de
        // fichiers doivent rester des indices ABSOLUS ("5.jpg".."9.jpg"),
        // pas relatifs à la fenêtre — sinon l'appelant HTTP ne saurait plus
        // reconstruire le nom depuis un indice de sortie ordinaire.
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string outDir = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, bytes);

            int written = await FfmpegFrames.ExtractAllAsync(Runner, sourcePath, outDir, rangeStart: 5, rangeEndExclusive: 10);

            Assert.Equal(5, written);
            for (int i = 5; i < 10; i++)
                Assert.True(File.Exists(Path.Combine(outDir, $"{i}.jpg")), $"{i}.jpg manquant");
            Assert.False(File.Exists(Path.Combine(outDir, "4.jpg")));
            Assert.False(File.Exists(Path.Combine(outDir, "10.jpg")));
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractAll_Rejects_A_Range_With_Only_One_Bound_Given()
    {
        var bytes = AviFixtures.Generate(frameCount: 6, gopSize: 3);
        string sourcePath = Path.Combine(Path.GetTempPath(), $"datamosher-src-{Guid.NewGuid():N}.avi");
        string outDir = TempDir();
        try
        {
            await File.WriteAllBytesAsync(sourcePath, bytes);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                FfmpegFrames.ExtractAllAsync(Runner, sourcePath, outDir, rangeStart: 2, rangeEndExclusive: null));
        }
        finally
        {
            File.Delete(sourcePath);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void ReadFrameRate_Matches_The_Fixture_Rate()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5, fps: 10);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);

        double fps = AviIndex.ReadFrameRate(buffer);

        Assert.Equal(10.0, fps, precision: 3);
    }

    [Fact]
    public void ReadFrameRate_Falls_Back_When_MicroSecPerFrame_Is_Zero()
    {
        var bytes = AviFixtures.Generate(frameCount: 6, gopSize: 3);
        var mutated = (byte[])bytes.Clone();
        var chunks = Riff.Walk(mutated, 0, mutated.Length);
        var avih = chunks.Single(c => c.Id == "avih");
        // dwMicroSecPerFrame = les 4 premiers octets de la charge utile.
        for (int i = 0; i < 4; i++) mutated[avih.DataStart + i] = 0;
        var buffer = FileBuffer.FromBytes("x.avi", mutated);

        double fps = AviIndex.ReadFrameRate(buffer);

        Assert.Equal(25.0, fps, precision: 3);
    }
}
