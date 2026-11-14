using DataGlitchCore.Core;
using DataMosher.Core;

namespace DataMosher.Server.Tests;

/// <summary>
/// Les frames touchées par une passe (spec du buffer de DataGlitchCore, §11) :
/// le parcours linéaire des plages et des frames donne les marques que donnait
/// l'ancienne recherche, frame par frame, et les marques se refont par union
/// des passes en vigueur.
/// </summary>
public sealed class BentFramesTests
{
    /// <summary>Des frames régulières : en-tête de chunk, préfixe protégé, charge utile.</summary>
    private static List<VideoFrame> Frames(int count, Random rng, int minLength = 0)
    {
        var frames = new List<VideoFrame>();
        long offset = 1000;
        for (int i = 0; i < count; i++)
        {
            int length = rng.Next(minLength, 3000);
            int vop = i % 5 == 0 ? rng.Next(0, 60) : 0;
            frames.Add(new VideoFrame(i, offset, length, i % 5 == 0, i % 5 == 0 ? FrameType.I : FrameType.P, vop));
            offset += 8 + length + (length & 1);
        }
        return frames;
    }

    /// <summary>L'ancien calcul : pour chaque écriture, la frame dont la zone destructible la contient.</summary>
    private static bool[] OldMarks(IReadOnlyList<VideoFrame> frames, IEnumerable<ByteRange> writes)
    {
        var marks = new bool[frames.Count];
        foreach (var write in writes)
        {
            var owner = frames.FirstOrDefault(f => write.Start >= f.DestroyableStart && write.Start < f.DestroyableStart + f.DestroyableLength);
            if (owner is not null) marks[owner.Number] = true;
        }
        return marks;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Touched_Frames_Are_Those_Of_The_Old_Search(int seed)
    {
        var rng = new Random(seed);
        var frames = Frames(200, rng);
        long end = frames[^1].Offset + 8 + frames[^1].Length + 100;
        using var buffer = FileBuffer.FromBytes("x.avi", new byte[end]);

        foreach (var scope in new[] { FrameScope.All, FrameScope.KeyframesOnly, FrameScope.InterFramesOnly })
        {
            var options = new DestructionOptions { Seed = rng.Next(), Density = rng.NextDouble() * 0.3, BlockSize = rng.Next(1, 40), Operator = DestructionOperator.Fixed, FixedValue = 7 };
            using var batch = DestructionEngine.BuildBatch(buffer, options, AviRegions.Build(frames, scope));

            // l'ancienne recherche, sur chaque bloc écrit ; la nouvelle, sur les plages du segment
            var blocks = batch.Runs().ToList();
            Assert.Equal(OldMarks(frames, blocks), BentFrames.Touched(frames, blocks));
        }
    }

    [Fact]
    public void Marks_Survive_Encoding()
    {
        var rng = new Random(7);
        foreach (int count in new[] { 0, 1, 7, 8, 9, 2036 })
        {
            var marks = Enumerable.Range(0, count).Select(_ => rng.Next(3) == 0).ToArray();
            Assert.Equal(marks, BentFrames.Decode(BentFrames.Encode(marks), count));
        }
    }

    [Fact]
    public void Merged_Passes_Keep_Their_Marks_And_A_Render_Key_Of_Their_Own()
    {
        var rng = new Random(5);
        var frames = Frames(50, rng, minLength: 100);
        long end = frames[^1].Offset + 8 + frames[^1].Length + 100;
        string dir = Directory.CreateTempSubdirectory("dgc-bent-").FullName;
        try
        {
            // une seule passe annulable : la précédente fusionne à chaque passe (spec §7)
            using var session = new MoshSession("merged", dir, "x.avi", FileBuffer.FromBytes("x.avi", new byte[end]), frames,
                Path.Combine(dir, "source.avi"), 200, 25, new FfmpegRunner("ffmpeg", "ffprobe"), maxUndoSteps: 1);
            var options = new DestructionOptions { Seed = 1, Density = 1, BlockSize = 16, Operator = DestructionOperator.Fixed, FixedValue = 9 };
            string untouched = session.CombinedHash();

            session.Destroy(FrameScope.CurrentFrame, 3, options);
            session.Destroy(FrameScope.CurrentFrame, 20, options);
            session.Destroy(FrameScope.CurrentFrame, 30, options);
            Assert.Equal(2, session.Journal.MergedPasses);
            Assert.Equal([3, 20, 30], Marked(session));

            // la base garde les frames des passes fusionnées, par l'union de leurs AppData
            session.Journal.Undo();
            session.RecomputeBent();
            Assert.False(session.Journal.CanUndo);
            Assert.Equal([3, 20], Marked(session));
            // la base seule n'est pas l'original : le rendu moshé a sa propre clé
            Assert.NotEqual(untouched, session.CombinedHash());

            session.Journal.ResetAll();
            session.RecomputeBent();
            Assert.Empty(Marked(session));
            Assert.Equal(untouched, session.CombinedHash());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static int[] Marked(MoshSession session) =>
        session.Bent.Select((b, i) => (b, i)).Where(x => x.b).Select(x => x.i).ToArray();

    [Fact]
    public void Undo_And_Redo_Rebuild_The_Marks_From_The_Passes()
    {
        var rng = new Random(5);
        var frames = Frames(50, rng, minLength: 100);
        long end = frames[^1].Offset + 8 + frames[^1].Length + 100;
        var (id, dir) = ("bent", Directory.CreateTempSubdirectory("dgc-bent-").FullName);
        try
        {
            using var session = new MoshSession(id, dir, "x.avi", FileBuffer.FromBytes("x.avi", new byte[end]), frames,
                Path.Combine(dir, "source.avi"), 200, 25, new FfmpegRunner("ffmpeg", "ffprobe"));
            var options = new DestructionOptions { Seed = 1, Density = 1, BlockSize = 16, Operator = DestructionOperator.Fixed, FixedValue = 9 };

            var first = session.Destroy(FrameScope.CurrentFrame, 3, options);
            var second = session.Destroy(FrameScope.CurrentFrame, 20, options);
            Assert.NotNull(first?.AppData);
            Assert.NotNull(second?.AppData);
            Assert.Equal([3, 20], session.Bent.Select((b, i) => (b, i)).Where(x => x.b).Select(x => x.i));

            session.Journal.Undo();
            session.RecomputeBent();
            Assert.Equal([3], session.Bent.Select((b, i) => (b, i)).Where(x => x.b).Select(x => x.i));

            session.Journal.Redo();
            session.RecomputeBent();
            Assert.Equal([3, 20], session.Bent.Select((b, i) => (b, i)).Where(x => x.b).Select(x => x.i));

            session.Journal.ResetAll();
            session.RecomputeBent();
            Assert.DoesNotContain(true, session.Bent);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
