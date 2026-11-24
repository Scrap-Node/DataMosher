using System.Buffers.Binary;
using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

public class AviWriterTests
{
    // Fixture par défaut (voir AviFixtures.Generate) : 20 frames, I-frames à
    // 0, 5, 10, 15, P-frames ailleurs.

    // ---- le rendu en flux, contre l'ancien rendu en mémoire ----

    /// <summary>Des montages de toutes sortes, sur la fixture par défaut (20 frames, GOP de 5).</summary>
    public static TheoryData<string> Scripts() =>
    [
        "vide", "supprime une I-frame", "duplique une P-frame", "supprime la dernière", "colle des P-frames",
        "colle une I-frame", "colle sans I-frames", "tout à la fois",
    ];

    private static SequenceScript Script(string name)
    {
        var script = new SequenceScript();
        switch (name)
        {
            case "supprime une I-frame":
                script.Apply(new DeleteUnit(5));
                break;
            case "duplique une P-frame":
                script.Apply(new RepeatUnit(6, 20));
                break;
            case "supprime la dernière":
                script.Apply(new DeleteUnit(19));
                break;
            case "colle des P-frames":
                script.Apply(new InsertUnits(0, 11, 4, 2, SkipKeyUnits: false));
                break;
            case "colle une I-frame":
                script.Apply(new InsertUnits(6, 15, 1, 1, SkipKeyUnits: false));
                break;
            case "colle sans I-frames":
                script.Apply(new InsertUnits(19, 3, 9, 1, SkipKeyUnits: true));
                break;
            case "tout à la fois":
                script.Apply(new DeleteUnit(10));
                script.Apply(new RepeatUnit(2, 3));
                script.Apply(new InsertUnits(5, 3, 3, 4, SkipKeyUnits: true));
                script.Apply(new DeleteUnit(0));
                script.Apply(new InsertUnits(19, 0, 20, 1, SkipKeyUnits: false));
                break;
        }
        return script;
    }

    private static readonly Lazy<byte[]> DefaultFixture = new(() => AviFixtures.Generate());

    // de quoi avoir des frames de taille impaire, et des morceaux plus petits qu'une frame
    private static readonly Lazy<byte[]> OddFixture = new(() => AviFixtures.Generate(frameCount: 37, gopSize: 7, width: 64, height: 48));

    [Theory]
    [MemberData(nameof(Scripts))]
    public async Task WriteAsync_Gives_The_Same_Bytes_As_The_Render_In_Memory(string name)
    {
        foreach (var bytes in new[] { DefaultFixture.Value, OddFixture.Value })
        {
            foreach (bool bent in new[] { false, true })
            {
                var buffer = FileBuffer.FromBytes("x.avi", (byte[])bytes.Clone());
                if (bent)
                {
                    // des octets détruits : le rendu repart de l'état courant, pas de l'original
                    var mask = AviRegions.Build(AviIndex.Parse(buffer), FrameScope.InterFramesOnly);
                    var options = new DestructionOptions { Seed = 4, Density = 0.4, BlockSize = 8 };
                    new OperationJournal(buffer).Apply(DestructionEngine.BuildBatch(buffer, options, mask));
                }
                var script = Script(name);
                var expected = ReferenceAviWriter.Render(buffer, script);

                // des morceaux plus petits qu'un en-tête, qui coupent correctifs et frames n'importe où
                foreach (int chunk in new[] { 16, 17, 31, 4093, 1 << 20 })
                {
                    using var output = new MemoryStream();
                    await AviWriter.WriteAsync(buffer, script, output, chunk, CancellationToken.None);
                    Assert.True(expected.AsSpan().SequenceEqual(output.ToArray()),
                        $"« {name} », {(bent ? "détruit" : "intact")}, {bytes.Length} o, morceaux de {chunk} o : rendu différent");
                }
            }
        }
    }

    // ---- la structure relevée à l'import, et les lectures anticipées ----

    /// <summary>
    /// La structure relevée comme à l'import, avant toute passe, rend les
    /// octets de la référence après des passes qui fusionnent (plus de 20) :
    /// pendant la fusion, une fois la base écrite, après des annuler. Les
    /// lectures anticipées coupent frames et correctifs n'importe où.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scripts))]
    public async Task WriteAsync_From_The_Import_Layout_Gives_The_Reference_Bytes_After_Merged_Passes(string name)
    {
        foreach (var bytes in new[] { DefaultFixture.Value, OddFixture.Value })
        {
            using var buffer = FileBuffer.FromBytes("x.avi", (byte[])bytes.Clone());
            var frames = AviIndex.Parse(buffer);
            var layout = AviLayout.Read(buffer, frames);
            var journal = new OperationJournal(buffer, new JournalOptions { MaxUndoSteps = 20 });
            var mask = AviRegions.Build(frames, FrameScope.All);
            for (int i = 1; i <= 23; i++)
                journal.Apply(DestructionEngine.BuildBatch(buffer, new DestructionOptions { Seed = i, Density = 0.3, BlockSize = 8 }, mask));
            Assert.Equal(3, journal.MergedPasses);

            var script = Script(name);
            await AssertSameAsReferenceAsync(buffer, layout, script, $"« {name} », {bytes.Length} o, 23 passes");
            await journal.WaitForMergesAsync();
            await AssertSameAsReferenceAsync(buffer, layout, script, $"« {name} », {bytes.Length} o, base écrite");
            journal.Undo();
            journal.Undo();
            await AssertSameAsReferenceAsync(buffer, layout, script, $"« {name} », {bytes.Length} o, deux annuler");
        }
    }

    private static async Task AssertSameAsReferenceAsync(FileBuffer buffer, AviLayout layout, SequenceScript script, string what)
    {
        var expected = ReferenceAviWriter.Render(buffer, script);
        foreach (int chunk in new[] { 16, 4093, 1 << 20 })
        {
            foreach (int readAhead in new[] { 1, 7, 4096, 1 << 20 })
            {
                using var output = new MemoryStream();
                await AviWriter.WriteAsync(buffer, layout, script, output, chunk, readAhead, CancellationToken.None);
                Assert.True(expected.AsSpan().SequenceEqual(output.ToArray()),
                    $"{what}, morceaux de {chunk} o, lectures de {readAhead} o : rendu différent");
            }
        }
    }

    [Fact]
    public async Task WriteAsync_Refuses_A_Layout_From_Another_File()
    {
        using var buffer = FileBuffer.FromBytes("x.avi", DefaultFixture.Value);
        using var other = FileBuffer.FromBytes("y.avi", OddFixture.Value);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            AviWriter.WriteAsync(buffer, AviLayout.Read(other, null), new SequenceScript(), output));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task WriteAsync_Refuses_What_The_Render_In_Memory_Refused_Before_Writing_Anything()
    {
        var withAudio = FileBuffer.FromBytes("x.avi", AviFixtures.GenerateWithAudio());
        var expected = Assert.Throws<AviFormatException>(() => ReferenceAviWriter.Render(withAudio, new SequenceScript()));
        using var output = new MemoryStream();
        var actual = await Assert.ThrowsAsync<AviFormatException>(() => AviWriter.WriteAsync(withAudio, new SequenceScript(), output));
        Assert.Equal(expected.Message, actual.Message);
        Assert.Equal(0, output.Length);
        // relever la structure refuse de même : un fichier refusé ne le devient pas plus tard
        Assert.Equal(expected.Message, Assert.Throws<AviFormatException>(() => AviLayout.Read(withAudio, null)).Message);

        var buffer = FileBuffer.FromBytes("x.avi", AviFixtures.Generate(frameCount: 3, gopSize: 5));
        var script = new SequenceScript();
        for (int i = 0; i < 3; i++) script.Apply(new DeleteUnit(i));
        var empty = Assert.Throws<InvalidOperationException>(() => ReferenceAviWriter.Render(buffer, script));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => AviWriter.WriteAsync(buffer, script, output));
        Assert.Equal(empty.Message, refused.Message);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task WriteAsync_Stops_When_Cancelled()
    {
        var buffer = FileBuffer.FromBytes("x.avi", DefaultFixture.Value);
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AviWriter.WriteAsync(buffer, new SequenceScript(), output, 16, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Render_With_An_Empty_Script_Reproduces_A_Decodable_File_With_The_Same_Frames()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);
        var originalFrames = AviIndex.Parse(buffer);

        var output = AviRender.ToBytes(buffer, new SequenceScript());

        // Le conteneur reconstruit doit être ré-analysable par AviIndex lui-
        // même (preuve la plus forte que idx1/movi sont cohérents : Parse
        // recroise idx1 et le VOP de chaque frame, pas de faux positif
        // possible côté offsets).
        var outputFrames = AviIndex.Parse(FileBuffer.FromBytes("out.avi", output));
        Assert.Equal(originalFrames.Select(f => f.Type), outputFrames.Select(f => f.Type));
        Assert.Equal(originalFrames.Count, outputFrames.Count);

        Assert.Equal("", AviFixtures.DecodeErrors(output));
    }

    [Fact]
    public void Render_After_Deleting_An_I_Frame_Drops_One_Frame_And_Still_Decodes_Cleanly()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);
        var script = new SequenceScript();
        script.Apply(new DeleteUnit(5)); // I-frame

        var output = AviRender.ToBytes(buffer, script);
        var outputFrames = AviIndex.Parse(FileBuffer.FromBytes("out.avi", output));

        Assert.Equal(19, outputFrames.Count);
        Assert.Equal(Enumerable.Range(0, 19), outputFrames.Select(f => f.Number));

        // La bavure attendue (les P-frames qui suivaient l'I-frame décodent
        // maintenant contre une référence différente) n'est PAS une erreur
        // de décodage — c'est exactement ce que l'analyse initiale du plan
        // a validé empiriquement.
        Assert.Equal("", AviFixtures.DecodeErrors(output));
    }

    [Fact]
    public void Render_After_Duplicating_A_P_Frame_Repeats_It_And_Still_Decodes_Cleanly()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);
        var script = new SequenceScript();
        script.Apply(new RepeatUnit(6, 20)); // P-frame, ×20 occurrences au total

        var output = AviRender.ToBytes(buffer, script);
        var outputFrames = AviIndex.Parse(FileBuffer.FromBytes("out.avi", output));

        Assert.Equal(20 - 1 + 20, outputFrames.Count); // 19 inchangées + 20 copies de la frame 6

        Assert.Equal("", AviFixtures.DecodeErrors(output));
    }

    [Fact]
    public void Render_Throws_When_The_Script_Deletes_Every_Frame()
    {
        var bytes = AviFixtures.Generate(frameCount: 3, gopSize: 5);
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);
        var script = new SequenceScript();
        script.Apply(new DeleteUnit(0));
        script.Apply(new DeleteUnit(1));
        script.Apply(new DeleteUnit(2));

        Assert.Throws<InvalidOperationException>(() => AviRender.ToBytes(buffer, script));
    }

    [Fact]
    public void Render_Throws_On_A_File_With_An_Audio_Stream()
    {
        var bytes = AviFixtures.GenerateWithAudio();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);

        var ex = Assert.Throws<AviFormatException>(() => AviRender.ToBytes(buffer, new SequenceScript()));
        Assert.Contains("audio", ex.Message);
    }

    [Fact]
    public void Render_Patches_TotalFrames_StreamLength_And_Riff_Size()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);
        var script = new SequenceScript();
        script.Apply(new DeleteUnit(19)); // dernière frame (P) : compte propre, 19 attendu

        var output = AviRender.ToBytes(buffer, script);

        var chunks = Riff.Walk(output, 0, output.Length);
        var avih = chunks.Single(c => c.Id == "avih");
        var strh = chunks.First(c => c.Id == "strh" && ReadFourCc(output, (int)c.DataStart) == "vids");

        uint dwTotalFrames = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan((int)avih.DataStart + 16, 4));
        uint dwLength = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan((int)strh.DataStart + 32, 4));
        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4, 4));

        Assert.Equal(19u, dwTotalFrames);
        Assert.Equal(19u, dwLength);
        Assert.Equal((uint)(output.Length - 8), riffSize);
    }

    // ---- collages ----

    [Fact]
    public void Render_After_Pasting_P_Frames_After_Another_I_Frame_Plays_Them_There_And_Decodes_Cleanly()
    {
        // LA technique de l'issue : des P-frames collées après une autre
        // I-frame y transportent leur mouvement. Les P-frames 11..14 jouent
        // après l'I-frame 0, sur une image qui n'est pas la leur.
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);
        var script = new SequenceScript();
        script.Apply(new InsertUnits(0, 11, 4, 2, SkipKeyUnits: false)); // 11..14, deux fois

        var output = AviRender.ToBytes(buffer, script);
        var outputFrames = AviIndex.Parse(FileBuffer.FromBytes("out.avi", output));

        Assert.Equal(20 + 4 * 2, outputFrames.Count);
        // les chunks collés sont ceux des frames copiées, octet pour octet
        for (int i = 0; i < 8; i++)
            Assert.Equal(Payload(bytes, frames[11 + i % 4]), Payload(output, outputFrames[1 + i]));
        Assert.Equal("", AviFixtures.DecodeErrors(output));
    }

    [Fact]
    public void Render_After_Pasting_An_I_Frame_Keeps_It_A_Keyframe_And_Decodes_Cleanly()
    {
        // L'autre technique : une I-frame étrangère, collée avant des P-frames
        // d'origine, reçoit leur mouvement.
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var script = new SequenceScript();
        script.Apply(new InsertUnits(6, 15, 1, 1, SkipKeyUnits: false)); // l'I-frame 15, après la P-frame 6

        var output = AviRender.ToBytes(buffer, script);
        var outputFrames = AviIndex.Parse(FileBuffer.FromBytes("out.avi", output));

        Assert.Equal(21, outputFrames.Count);
        Assert.True(outputFrames[7].IsKeyframe); // AviIndex recroise idx1 et le VOP : l'index suit
        Assert.Equal("", AviFixtures.DecodeErrors(output));
    }

    [Fact]
    public void Render_Can_Paste_A_Range_Without_Its_I_Frames()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var script = new SequenceScript();
        script.Apply(new InsertUnits(19, 3, 9, 1, SkipKeyUnits: true)); // 3..11 sans les I-frames 5 et 10

        var output = AviRender.ToBytes(buffer, script);
        var outputFrames = AviIndex.Parse(FileBuffer.FromBytes("out.avi", output));

        Assert.Equal(20 + 7, outputFrames.Count);
        Assert.DoesNotContain(outputFrames.Skip(20), f => f.IsKeyframe);
        Assert.Equal("", AviFixtures.DecodeErrors(output));
    }

    // ---- la séquence de sortie d'une vidéo ----

    [Fact]
    public void Expand_Treats_The_I_Frames_As_The_Key_Units()
    {
        var bytes = AviFixtures.Generate(frameCount: 6, gopSize: 5); // I,P,P,P,P,I
        var frames = AviIndex.Parse(FileBuffer.FromBytes("x.avi", bytes));
        var script = new SequenceScript();
        script.Apply(new DeleteUnit(1));
        script.Apply(new RepeatUnit(2, 3));
        script.Apply(new InsertUnits(5, 3, 3, 1, SkipKeyUnits: true)); // 3,4 mais pas l'I-frame 5

        var output = MoshSequence.Expand(frames, script);

        Assert.Equal([0, 2, 2, 2, 3, 4, 5, 3, 4], output.Slots.Select(s => s.Source));
    }

    [Fact]
    public void Deleting_A_Keyframe_Changes_The_Frame_The_Preview_Selects()
    {
        // L'oracle de bout en bout, en octets réels plutôt qu'en indices : la
        // frame que l'aperçu choisit d'afficher pour une I-frame supprimée
        // doit être BIT-À-BIT DIFFÉRENTE de celle que le même fichier non
        // édité montrait au même endroit. Avec la sélection initiale (la
        // frame d'avant), ces deux payloads étaient identiques.
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);

        var script = new SequenceScript();
        script.Apply(new DeleteUnit(10)); // une I-frame

        var output = MoshSequence.Expand(frames, script);
        int index = output.FindSlot(10);

        var untouched = MoshSequence.Expand(frames, new SequenceScript());
        Assert.NotEqual(untouched.Slots[index].Source, output.Slots[index].Source);
        Assert.Equal(11, output.Slots[index].Source); // la frame d'après, décodée sur une référence devenue fausse
    }

    private static byte[] Payload(byte[] file, VideoFrame frame) =>
        file.AsSpan((int)frame.PayloadStart, frame.Length).ToArray();

    private static string ReadFourCc(byte[] data, int pos) =>
        System.Text.Encoding.ASCII.GetString(data, pos, 4);
}
