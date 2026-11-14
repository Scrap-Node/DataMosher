using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

public class AviRegionsTests
{
    // Fixture par défaut (voir AviFixtures.Generate) : 20 frames, I-frames à
    // 0, 5, 10, 15, P-frames ailleurs.

    [Fact]
    public void Vop_Offset_Is_Zero_For_P_Frames_And_Positive_For_I_Frames()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);

        var frames = AviIndex.Parse(buffer);

        foreach (var frame in frames)
        {
            if (frame.IsKeyframe)
                Assert.True(frame.VopOffset > 0, $"frame {frame.Number} (I) : VopOffset attendu > 0, obtenu {frame.VopOffset}");
            else
                Assert.Equal(0, frame.VopOffset);
        }
    }

    [Fact]
    public void Regions_Are_Empty_When_Every_Frame_Is_Shorter_Than_The_Guard()
    {
        // Length(4) - VopOffset(0) - VopHeaderGuard(8) = -4 : rien à protéger
        // qui laisse encore quelque chose à détruire derrière.
        var tinyFrame = new VideoFrame(0, Offset: 0, Length: 4, IsKeyframe: false, Type: FrameType.P, VopOffset: 0);

        var mask = AviRegions.Build([tinyFrame], FrameScope.All);

        Assert.Empty(mask.Regions);
    }

    [Fact]
    public void Regions_Are_Inside_Frame_Payloads_And_Sorted()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);

        var mask = AviRegions.Build(frames, FrameScope.All);

        Assert.NotEmpty(mask.Regions);
        for (int i = 1; i < mask.Regions.Count; i++)
            Assert.True(mask.Regions[i].Start >= mask.Regions[i - 1].End);

        foreach (var region in mask.Regions)
        {
            var owner = frames.Single(f => region.Start == f.DestroyableStart);
            Assert.Equal(owner.DestroyableStart + owner.DestroyableLength, region.End);
            Assert.True(region.Start >= owner.PayloadStart);
            Assert.True(region.End <= owner.PayloadStart + owner.Length);
        }
    }

    [Fact]
    public void Regions_Exclude_Every_Chunk_Header_Vop_Header_And_Pad_Byte()
    {
        var bytes = AviFixtures.Generate();
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);
        var chunks = Riff.Walk(bytes, 0, bytes.Length);
        var mask = AviRegions.Build(frames, FrameScope.All);

        var destructible = new bool[bytes.Length];
        foreach (var r in mask.Regions)
            for (int b = r.Start; b < r.End; b++) destructible[b] = true;

        foreach (var chunk in chunks.Where(c => c.Id is "00dc" or "00db"))
        {
            for (int b = chunk.Start; b < chunk.Start + 8; b++)
                Assert.False(destructible[b], $"octet {b} (entête du chunk {chunk.Id}@{chunk.Start}) marqué destructible");
        }
        foreach (var frame in frames)
        {
            for (int b = frame.PayloadStart; b < frame.DestroyableStart; b++)
                Assert.False(destructible[b], $"octet {b} (préfixe VOP protégé de la frame {frame.Number}) marqué destructible");
        }
    }

    [Fact]
    public void Frame_Scope_Filters_Which_Frames_Contribute_Regions()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);

        var keyOnly = AviRegions.Build(frames, FrameScope.KeyframesOnly);
        var interOnly = AviRegions.Build(frames, FrameScope.InterFramesOnly);
        var current = AviRegions.Build(frames, FrameScope.CurrentFrame, currentFrame: 6);

        Assert.Equal(frames.Count(f => f.IsKeyframe), keyOnly.Regions.Count);
        Assert.Equal(frames.Count(f => !f.IsKeyframe && f.DestroyableLength > 0), interOnly.Regions.Count);
        var singleRegion = Assert.Single(current.Regions);
        var frame6 = frames.Single(f => f.Number == 6);
        Assert.Equal(frame6.DestroyableStart, singleRegion.Start);
    }

    // ---- l'invariant central : Parse ne peut pas voir la destruction ----

    [Fact]
    public void Parse_On_A_Fully_Bent_Buffer_Returns_An_Identical_Frame_List()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var original = AviIndex.Parse(buffer);

        var mask = AviRegions.Build(original, FrameScope.All);
        var opts = new DestructionOptions { Seed = 1, Density = 1.0, BlockSize = 8, Operator = DestructionOperator.Fixed, FixedValue = 0xFF };
        new OperationJournal(buffer).Apply(DestructionEngine.BuildBatch(buffer, opts, mask));

        var bent = AviIndex.Parse(buffer); // ré-analyse le buffer désormais bendé

        Assert.Equal(original, bent);
    }

    [Fact]
    public void Bending_Leaves_Every_Byte_Outside_Movi_Payloads_Identical()
    {
        var original = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", (byte[])original.Clone());
        var frames = AviIndex.Parse(buffer);
        var mask = AviRegions.Build(frames, FrameScope.All);
        var opts = new DestructionOptions { Seed = 1, Density = 1.0, BlockSize = 8, Operator = DestructionOperator.Xor, XorMask = 0xAA };
        new OperationJournal(buffer).Apply(DestructionEngine.BuildBatch(buffer, opts, mask));

        var current = buffer.CurrentView.ReadAll();
        var destructible = new bool[original.Length];
        foreach (var r in mask.Regions)
            for (int b = r.Start; b < r.End; b++) destructible[b] = true;

        for (int i = 0; i < original.Length; i++)
        {
            if (!destructible[i]) Assert.Equal(original[i], current[i]);
        }
    }

    [Fact]
    public void Render_On_A_Bent_Buffer_Produces_A_File_That_Still_Parses()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);
        var mask = AviRegions.Build(frames, FrameScope.All);
        var opts = new DestructionOptions { Seed = 1, Density = 1.0, BlockSize = 8, Operator = DestructionOperator.Fixed, FixedValue = 0xFF };
        new OperationJournal(buffer).Apply(DestructionEngine.BuildBatch(buffer, opts, mask));

        var output = AviRender.ToBytes(buffer, new SequenceScript()); // script vide : juste reconstruire

        var reparsed = AviIndex.Parse(FileBuffer.FromBytes("out.avi", output));
        Assert.Equal(20, reparsed.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(42)]
    [InlineData(9999)]
    public void Render_On_A_Bent_Buffer_Decodes_Every_Frame_With_Visible_Damage(int seed)
    {
        // Densité 1.0 + Fixed (chaque octet forcé à une valeur constante,
        // le changement maximal possible par octet) : le pire cas
        // raisonnable pour la garde VOP (VopHeaderGuard = 8). Plusieurs
        // seeds, pas un seul : "mesuré, pas supposé" veut dire vérifié pour
        // de vrai plutôt que la première fois qui marche.
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);
        var mask = AviRegions.Build(frames, FrameScope.All);
        var opts = new DestructionOptions { Seed = seed, Density = 1.0, BlockSize = 8, Operator = DestructionOperator.Fixed, FixedValue = 0xFF };
        new OperationJournal(buffer).Apply(DestructionEngine.BuildBatch(buffer, opts, mask));

        var output = AviRender.ToBytes(buffer, new SequenceScript());
        var report = AviFixtures.Decode(output);

        // Le décodeur ne renonce pas...
        Assert.Equal(0, report.ExitCode);
        Assert.Equal(20, report.DecodedFrames);
        // ...mais l'oracle POSITIF compte : sans lui, un masque vide (bug
        // facile à écrire) passerait ces deux assertions haut la main.
        Assert.True(report.ErrorLines > 0, "aucune erreur de décodage — la destruction n'a rien endommagé de visible");
    }

    [Fact]
    public void Bending_Composes_With_Frame_Deletion()
    {
        var bytes = AviFixtures.Generate(frameCount: 20, gopSize: 5);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);
        var frames = AviIndex.Parse(buffer);

        // P-frames seulement : bender une I-frame la ferait déjà échouer au
        // ré-analyse qu'AviWriter fait en interne — pas une
        // limitation de ce test, juste un scénario réaliste (v1 ne
        // recommande de bender les I-frames qu'à densité modérée).
        var mask = AviRegions.Build(frames, FrameScope.InterFramesOnly);
        var opts = new DestructionOptions { Seed = 1, Density = 0.5, BlockSize = 16, Operator = DestructionOperator.Xor, XorMask = 0x33 };
        new OperationJournal(buffer).Apply(DestructionEngine.BuildBatch(buffer, opts, mask));

        var script = new SequenceScript();
        script.Apply(new DeleteUnit(5)); // une I-frame, en plus de la destruction d'octets

        var output = AviRender.ToBytes(buffer, script);
        var reparsed = AviIndex.Parse(FileBuffer.FromBytes("out.avi", output));
        var report = AviFixtures.Decode(output);

        Assert.Equal(19, reparsed.Count);
        Assert.Equal(0, report.ExitCode);
    }
}
