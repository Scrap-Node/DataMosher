using System.Text;
using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

public class AviIndexTests
{
    // ---- constructeur de fixture RIFF synthétique minimale (dupliqué de
    // RiffTests côté DataGlitchCore.Core.Tests : pas de visibilité
    // inter-assembly pour des helpers privés, et ça reste trivial) ----

    private static byte[] Bytes(string fourCc) => Encoding.ASCII.GetBytes(fourCc);

    private static byte[] Chunk(string id, byte[] content)
    {
        var bytes = new List<byte>();
        bytes.AddRange(Bytes(id));
        bytes.AddRange(BitConverter.GetBytes((uint)content.Length));
        bytes.AddRange(content);
        if (content.Length % 2 != 0) bytes.Add(0);
        return [.. bytes];
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    // ---- fichier réel, généré par ffmpeg (voir AviFixtures) ----

    [Fact]
    public void Parse_Finds_The_Expected_Keyframes_On_A_Fresh_Ffmpeg_Fixture()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);

        var frames = AviIndex.Parse(buffer);

        Assert.Equal(20, frames.Count);
        Assert.Equal(Enumerable.Range(0, 20), frames.Select(f => f.Number));

        var keyframeNumbers = frames.Where(f => f.IsKeyframe).Select(f => f.Number);
        Assert.Equal(new[] { 0, 5, 10, 15 }, keyframeNumbers);

        foreach (var frame in frames)
        {
            Assert.Equal(frame.IsKeyframe, frame.Type == FrameType.I);
            if (!frame.IsKeyframe) Assert.Equal(FrameType.P, frame.Type);
            Assert.True(frame.Length > 0);
        }

        // les offsets sont ceux de vrais chunks distincts, dans l'ordre du fichier
        var offsets = frames.Select(f => f.Offset).ToList();
        Assert.Equal(offsets.OrderBy(o => o), offsets);
        Assert.Equal(offsets.Distinct().Count(), offsets.Count);
    }

    [Fact]
    public void Parse_Frame_Offsets_Match_An_Independent_Riff_Walk()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("fixture.avi", bytes);

        var frames = AviIndex.Parse(buffer);

        // Repère les chunks "00dc" directement via Riff.Walk, sans passer
        // par AviIndex : les deux chemins doivent s'accorder exactement sur
        // les offsets, preuve que l'un ne fait pas que refléter l'autre par
        // construction.
        var chunks = Riff.Walk(bytes, 0, bytes.Length);
        var videoChunkOffsets = chunks.Where(c => c.Id == "00dc").Select(c => c.Start).ToList();

        Assert.Equal(videoChunkOffsets, frames.Select(f => f.Offset));
    }

    [Fact]
    public void Parse_Throws_On_A_Non_Avi_Riff_File()
    {
        // RIFF/WAVE minimal : structure RIFF valide, mais pas un AVI.
        var content = Concat(Bytes("WAVE"), Chunk("fmt ", [1, 2]));
        var bytes = Chunk("RIFF", content);
        var buffer = FileBuffer.FromBytes("x.wav", bytes);

        Assert.Throws<AviFormatException>(() => AviIndex.Parse(buffer));
    }

    [Fact]
    public void Parse_Throws_On_An_Opendml_Avix_Marker()
    {
        // La garde AVIX est vérifiée avant tout le reste (hdrl/movi/idx1
        // réels pas nécessaires pour ce test).
        var avix = Chunk("LIST", Bytes("AVIX"));
        var content = Concat(Bytes("AVI "), avix);
        var bytes = Chunk("RIFF", content);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);

        var ex = Assert.Throws<AviFormatException>(() => AviIndex.Parse(buffer));
        Assert.Contains("OpenDML", ex.Message);
    }

    [Fact]
    public void Parse_Throws_When_Idx1_Is_Missing()
    {
        var bytes = AviFixtures.Generate();
        var chunks = Riff.Walk(bytes, 0, bytes.Length);
        var idx1 = chunks.Single(c => c.Id == "idx1");

        // Tronque juste avant idx1, et corrige la taille déclarée du RIFF
        // englobant pour que l'enveloppe reste cohérente avec la troncature
        // — sinon Riff.Walk lèverait lui-même pour débordement, avant même
        // d'atteindre la vérification "idx1 absent" qu'on veut isoler ici.
        var truncated = bytes[..(int)idx1.Start];
        uint newRiffSize = (uint)(truncated.Length - 8);
        BitConverter.GetBytes(newRiffSize).CopyTo(truncated, 4);

        var buffer = FileBuffer.FromBytes("x.avi", truncated);

        var ex = Assert.Throws<AviFormatException>(() => AviIndex.Parse(buffer));
        Assert.Contains("idx1", ex.Message);
    }

    [Fact]
    public void Parse_Throws_When_A_Video_Chunk_Has_No_Matching_Idx1_Entry()
    {
        var bytes = AviFixtures.Generate();
        var chunks = Riff.Walk(bytes, 0, bytes.Length);
        var idx1 = chunks.Single(c => c.Id == "idx1");

        // Décale d'un seul octet le dwOffset du tout premier enregistrement
        // idx1 : il ne pointe plus exactement sur le début d'aucun chunk, et
        // le chunk vidéo qu'il décrivait à l'origine n'a alors plus aucune
        // entrée idx1 qui lui corresponde.
        var mutated = (byte[])bytes.Clone();
        int offsetField = (int)idx1.DataStart + 8; // FourCC(4) + flags(4), puis offset
        uint original = BitConverter.ToUInt32(mutated, offsetField);
        BitConverter.GetBytes(original + 1).CopyTo(mutated, offsetField);

        var buffer = FileBuffer.FromBytes("x.avi", mutated);

        var ex = Assert.Throws<AviFormatException>(() => AviIndex.Parse(buffer));
        Assert.Contains("idx1", ex.Message);
    }

    [Fact]
    public void Parse_Throws_When_Idx1_Keyframe_Flag_Disagrees_With_The_Vop_Header()
    {
        var bytes = AviFixtures.Generate(); // I-frames à 0, 5, 10, 15 (gop=5)
        var chunks = Riff.Walk(bytes, 0, bytes.Length);
        var idx1 = chunks.Single(c => c.Id == "idx1");

        // Échange les drapeaux AVIIF_KEYFRAME des deux tout premiers
        // enregistrements idx1 (frame 0 = I, frame 1 = P) : chacun ne
        // correspond alors plus au vrai type VOP de sa frame. AVIIF_KEYFRAME
        // (0x10) est le seul bit non nul ici, échanger l'octet de poids
        // faible du champ (little-endian) suffit à échanger tout le
        // drapeau.
        var mutated = (byte[])bytes.Clone();
        int flags0 = (int)idx1.DataStart + 4;
        int flags1 = (int)idx1.DataStart + 16 + 4;
        (mutated[flags0], mutated[flags1]) = (mutated[flags1], mutated[flags0]);

        var buffer = FileBuffer.FromBytes("x.avi", mutated);

        var ex = Assert.Throws<AviFormatException>(() => AviIndex.Parse(buffer));
        Assert.Contains("désaccord", ex.Message);
    }
}
