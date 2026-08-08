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

        var output = AviWriter.Render(buffer, new MoshScript());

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
        var script = new MoshScript();
        script.Apply(new DeleteFrame(5)); // I-frame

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
        var script = new MoshScript();
        script.Apply(new DuplicateFrame(6, 20)); // P-frame, ×20 occurrences au total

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
        var script = new MoshScript();
        script.Apply(new DeleteFrame(0));
        script.Apply(new DeleteFrame(1));
        script.Apply(new DeleteFrame(2));

        Assert.Throws<InvalidOperationException>(() => AviWriter.Render(buffer, script));
    }

    [Fact]
    public void Render_Throws_On_A_File_With_An_Audio_Stream()
    {
        var bytes = AviFixtures.GenerateWithAudio();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);

        var ex = Assert.Throws<AviFormatException>(() => AviWriter.Render(buffer, new MoshScript()));
        Assert.Contains("audio", ex.Message);
    }

    [Fact]
    public void Render_Patches_TotalFrames_StreamLength_And_Riff_Size()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);
        var script = new MoshScript();
        script.Apply(new DeleteFrame(19)); // dernière frame (P) : compte propre, 19 attendu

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

    [Fact]
    public void MapToOutputFrameNumbers_Reflects_Deletions_And_Duplications()
    {
        var bytes = AviFixtures.Generate(frameCount: 6, gopSize: 5); // I,P,P,P,P,I
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);
        var script = new MoshScript();
        script.Apply(new DeleteFrame(1));
        script.Apply(new DuplicateFrame(2, 3));

        var mapped = AviWriter.MapToOutputFrameNumbers(frames, script);

        Assert.Equal([0, 2, 2, 2, 3, 4, 5], mapped);
    }

    [Fact]
    public void MapToOutputFrameNumbers_On_An_Empty_Script_Is_The_Identity()
    {
        var bytes = AviFixtures.Generate(frameCount: 6, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);

        var mapped = AviWriter.MapToOutputFrameNumbers(frames, new MoshScript());

        Assert.Equal(frames.Select(f => f.Number), mapped);
    }

    private static string ReadFourCc(byte[] data, int pos) =>
        System.Text.Encoding.ASCII.GetString(data, pos, 4);
}
