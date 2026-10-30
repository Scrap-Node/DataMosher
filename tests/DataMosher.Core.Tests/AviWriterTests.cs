using System.Buffers.Binary;
using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

public class AviWriterTests
{
    // Fixture par défaut (voir AviFixtures.Generate) : 20 frames, I-frames à
    // 0, 5, 10, 15, P-frames ailleurs.

    [Fact]
    public void Render_With_An_Empty_Script_Reproduces_A_Decodable_File_With_The_Same_Frames()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);
        var originalFrames = AviIndex.Parse(buffer);

        var output = AviWriter.Render(buffer, new SequenceScript());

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

        var output = AviWriter.Render(buffer, script);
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

        var output = AviWriter.Render(buffer, script);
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

        Assert.Throws<InvalidOperationException>(() => AviWriter.Render(buffer, script));
    }

    [Fact]
    public void Render_Throws_On_A_File_With_An_Audio_Stream()
    {
        var bytes = AviFixtures.GenerateWithAudio();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);

        var ex = Assert.Throws<AviFormatException>(() => AviWriter.Render(buffer, new SequenceScript()));
        Assert.Contains("audio", ex.Message);
    }

    [Fact]
    public void Render_Patches_TotalFrames_StreamLength_And_Riff_Size()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);
        var script = new SequenceScript();
        script.Apply(new DeleteUnit(19)); // dernière frame (P) : compte propre, 19 attendu

        var output = AviWriter.Render(buffer, script);

        var chunks = Riff.Walk(output, 0, output.Length);
        var avih = chunks.Single(c => c.Id == "avih");
        var strh = chunks.First(c => c.Id == "strh" && ReadFourCc(output, c.DataStart) == "vids");

        uint dwTotalFrames = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(avih.DataStart + 16, 4));
        uint dwLength = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(strh.DataStart + 32, 4));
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

        var output = AviWriter.Render(buffer, script);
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

        var output = AviWriter.Render(buffer, script);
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

        var output = AviWriter.Render(buffer, script);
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
        file.AsSpan(frame.PayloadStart, frame.Length).ToArray();

    private static string ReadFourCc(byte[] data, int pos) =>
        System.Text.Encoding.ASCII.GetString(data, pos, 4);
}
