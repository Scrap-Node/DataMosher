using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

/// <summary>
/// La garde de l'en-tête VOP suit la longueur réelle de l'en-tête. Celle-ci
/// dépend de la base de temps : vop_time_increment s'écrit sur 15 bits à
/// 30000/1001 (5 à 25 im/s), et l'en-tête d'une P-frame dépasse alors les 8
/// octets de <see cref="VideoFrame.VopHeaderGuard"/>. Une passe pouvait
/// mettre vop_fcode_forward à 0 : ffmpeg jette la frame (« header damaged »).
/// </summary>
public sealed class VopHeaderGuardTests
{
    private const int Frames = 90;

    public static TheoryData<string> Rates() => new() { "30000/1001", "24000/1001", "60000/1001", "25", "30" };

    [Theory]
    [MemberData(nameof(Rates))]
    public void A_Default_Pass_Keeps_Every_Frame(string rate)
    {
        var source = AviFixtures.GenerateAtRate(rate, Frames);
        foreach (int seed in new[] { 1, 2, 3, 1234 })
        {
            // les réglages par défaut du front : Xor 0xFF, 30 %, blocs de 64, toutes les frames
            var options = new DestructionOptions
            {
                Seed = seed, Density = 0.3, BlockSize = 64, Operator = DestructionOperator.Xor, XorMask = 0xFF,
            };
            Assert.Equal((rate, seed, Frames), (rate, seed, DecodedAfter(source, options)));
        }
    }

    [Theory]
    [MemberData(nameof(Rates))]
    public void Even_A_Full_Density_Pass_Keeps_Every_Frame(string rate)
    {
        var source = AviFixtures.GenerateAtRate(rate, Frames);
        DestructionOptions[] worst =
        [
            new() { Seed = 1, Density = 1.0, BlockSize = 8, Operator = DestructionOperator.Xor, XorMask = 0xFF },
            new() { Seed = 2, Density = 1.0, BlockSize = 8, Operator = DestructionOperator.Fixed, FixedValue = 0x00 },
            new() { Seed = 3, Density = 1.0, BlockSize = 8, Operator = DestructionOperator.Fixed, FixedValue = 0xFF },
        ];
        foreach (var options in worst)
            Assert.Equal((rate, options.Operator, Frames), (rate, options.Operator, DecodedAfter(source, options)));
    }

    [Theory]
    [InlineData("10", 8)]
    [InlineData("25", 8)]
    [InlineData("30", 8)]
    [InlineData("30000/1001", 9)]
    [InlineData("24000/1001", 9)]
    [InlineData("60000/1001", 9)]
    public void The_Guard_Grows_Only_Where_The_Header_Outgrows_Eight_Bytes(string rate, int pGuard)
    {
        // à 8 octets partout, le masque et donc les octets d'une passe restent ceux d'avant
        var frames = AviIndex.Parse(FileBuffer.FromBytes("x.avi", AviFixtures.GenerateAtRate(rate, 70)));

        Assert.All(frames.Where(f => f.Type == FrameType.I), f => Assert.Equal(VideoFrame.VopHeaderGuard, f.HeaderGuard));
        Assert.All(frames.Where(f => f.Type == FrameType.P), f => Assert.Equal(pGuard, f.HeaderGuard));
    }

    /// <summary>
    /// Des encodages qui changent la longueur des en-têtes : la cadence, et
    /// l'entrelacement, le quart de pixel (un VOL de version 5), les matrices
    /// de quantification, le VOL global rangé dans le "strf", la partition
    /// des données. 70 frames franchissent deux fois la seconde, où
    /// modulo_time_base prend un bit de plus.
    /// </summary>
    public static TheoryData<string, string[]> Encodings()
    {
        string matrix = string.Join(",", Enumerable.Range(0, 64).Select(i => 8 + i % 24));
        return new()
        {
            { "10", [] },
            { "25", [] },
            { "30000/1001", [] },
            { "24000/1001", [] },
            { "60000/1001", [] },
            { "30000/1001", ["-flags", "+ildct"] },
            { "30000/1001", ["-flags", "+qpel"] },
            { "30000/1001", ["-mpeg_quant", "1"] },
            { "30000/1001", ["-mpeg_quant", "1", "-intra_matrix", matrix, "-inter_matrix", matrix] },
            { "30000/1001", ["-flags", "+global_header"] },
            { "30000/1001", ["-data_partitioning", "1"] },
        };
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public void The_Header_Reads_The_Way_FFmpeg_Reads_It(string rate, string[] extra)
    {
        // l'oracle : le type, vop_quant, vop_fcode_forward et vop_time_increment
        // que le décodeur de ffmpeg lit. Le dernier lu ferme l'en-tête : tombé
        // juste, la longueur mesurée l'est aussi.
        var bytes = AviFixtures.GenerateAtRate(rate, 70, extra: extra);
        var headers = new List<VopHeader?>();
        AviIndex.Parse(FileBuffer.FromBytes("x.avi", bytes).Current, headers);

        var expected = AviFixtures.DecoderVopHeaders(bytes, frameCount: 70);
        var actual = headers.Select(h => h is null
            ? ('?', 0, 0, 0)
            : (h.Type.ToString()[0], h.Quant, h.Type == FrameType.I ? 1 : h.FCode, h.TimeIncrement)).ToList();

        Assert.Equal(70, actual.Count);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(1, false, false, 5)]
    [InlineData(1, true, true, 7)]
    [InlineData(2, true, true, 4)]
    public void A_VOL_Ffmpeg_Never_Writes_Reads_Field_By_Field(int verId, bool extendedAspect, bool vbv, int quantPrecision)
    {
        // ce que ffmpeg n'écrit pas (paramètres VBV, rapport d'aspect étendu,
        // not_8_bit), écrit champ par champ d'après ISO/IEC 14496-2 §6.2.3
        var w = new BitWriter();
        w.Put(0x00000120, 32);
        w.Put(0, 1).Put(1, 8); // random_accessible_vol, video_object_type_indication
        w.Put(1, 1).Put(verId, 4).Put(1, 3); // is_object_layer_identifier, verid, priority
        w.Put(extendedAspect ? 0xF : 1, 4);
        if (extendedAspect) w.Put(12, 8).Put(11, 8);
        w.Put(1, 1).Put(1, 2).Put(1, 1).Put(vbv ? 1 : 0, 1); // vol_control_parameters, chroma_format, low_delay, vbv_parameters
        if (vbv)
        {
            w.Put(0x1234, 15).Put(1, 1).Put(0x0567, 15).Put(1, 1); // bit_rate
            w.Put(0x0FED, 15).Put(1, 1).Put(5, 3); // vbv_buffer_size
            w.Put(0x2AB, 11).Put(1, 1).Put(0x1CD, 15).Put(1, 1); // vbv_occupancy
        }
        w.Put(0, 2).Put(1, 1).Put(30000, 16).Put(1, 1); // rectangulaire, vop_time_increment_resolution
        w.Put(1, 1).Put(1001, 15); // fixed_vop_rate, fixed_vop_time_increment
        w.Put(1, 1).Put(160, 13).Put(1, 1).Put(120, 13).Put(1, 1);
        w.Put(0, 1).Put(1, 1).Put(0, verId == 1 ? 1 : 2); // interlaced, obmc_disable, sprite_enable
        w.Put(quantPrecision != 5 ? 1 : 0, 1);
        if (quantPrecision != 5) w.Put(quantPrecision, 4).Put(8, 4); // quant_precision, bits_per_pixel
        w.Put(0, 1); // quant_type
        if (verId != 1) w.Put(0, 1); // quarter_sample
        w.Put(1, 1).Put(1, 1).Put(0, 1); // complexity_estimation_disable, resync_marker_disable, data_partitioned
        if (verId != 1) w.Put(0, 1).Put(0, 1); // newpred_enable, reduced_resolution_vop_enable
        w.Put(0, 1); // scalability

        var vol = Mpeg4Headers.ParseVol(w.Bytes());

        Assert.Equal(new VolHeader(15, Interlaced: false, QuantPrecision: quantPrecision), vol);

        // un VOP P à cette précision : vop_quant sur quantPrecision bits, puis vop_fcode_forward
        var vop = new BitWriter().Put(0x1B6, 32).Put(1, 2).Put(0, 1).Put(1, 1).Put(777, 15).Put(1, 1).Put(1, 1)
            .Put(0, 1).Put(0, 3).Put(3, quantPrecision).Put(2, 3).Put(0xFF, 8);
        var header = Mpeg4Headers.ParseVop(vop.Bytes(), vol!);
        Assert.Equal(new VopHeader(FrameType.P, 777, Coded: true, Quant: 3, FCode: 2, Bits: 32 + 2 + 1 + 1 + 15 + 1 + 1 + 1 + 3 + quantPrecision + 3), header);
    }

    [Theory]
    [InlineData("complexity_estimation")]
    [InlineData("newpred")]
    [InlineData("reduced_resolution")]
    [InlineData("sprite")]
    [InlineData("shape")]
    public void A_VOL_It_Cannot_Measure_Leaves_The_Old_Guard(string feature)
    {
        var w = new BitWriter();
        w.Put(0x00000120, 32).Put(0, 1).Put(1, 8).Put(1, 1).Put(2, 4).Put(1, 3).Put(1, 4).Put(0, 1);
        w.Put(feature == "shape" ? 2 : 0, 2).Put(1, 1).Put(25, 16).Put(1, 1).Put(0, 1);
        w.Put(1, 1).Put(160, 13).Put(1, 1).Put(120, 13).Put(1, 1);
        w.Put(0, 1).Put(1, 1).Put(feature == "sprite" ? 2 : 0, 2).Put(0, 1).Put(0, 1).Put(0, 1);
        w.Put(feature == "complexity_estimation" ? 0 : 1, 1).Put(1, 1).Put(0, 1);
        w.Put(feature == "newpred" ? 1 : 0, 1).Put(feature == "reduced_resolution" ? 1 : 0, 1).Put(0, 1).Put(0, 16);

        Assert.Null(Mpeg4Headers.ParseVol(w.Bytes()));
    }

    [Fact]
    public void Damaged_Headers_Never_Throw()
    {
        // n'importe quels octets : un VOL ou un VOP illisible rend null, jamais une exception
        var rng = new Random(7);
        var vol = new VolHeader(15, Interlaced: false, QuantPrecision: 5);
        for (int i = 0; i < 20_000; i++)
        {
            var bytes = new byte[rng.Next(0, 80)];
            rng.NextBytes(bytes);
            if (bytes.Length >= 4 && rng.Next(2) == 0) new byte[] { 0x00, 0x00, 0x01, (byte)(rng.Next(2) == 0 ? 0x20 : 0xB6) }.CopyTo(bytes, 0);
            Mpeg4Headers.ParseVol(bytes);
            Mpeg4Headers.ParseVop(bytes, vol);
        }
    }

    private static int DecodedAfter(byte[] source, DestructionOptions options)
    {
        var buffer = FileBuffer.FromBytes("x.avi", (byte[])source.Clone());
        var mask = AviRegions.Build(AviIndex.Parse(buffer), FrameScope.All);
        new OperationJournal(buffer).Apply(DestructionEngine.BuildBatch(buffer, options, mask));
        return AviFixtures.Decode(AviRender.ToBytes(buffer, new SequenceScript())).DecodedFrames;
    }
}

/// <summary>Écriture bit à bit, poids fort en tête : de quoi poser des en-têtes champ par champ.</summary>
internal sealed class BitWriter
{
    private readonly List<bool> _bits = [];

    public BitWriter Put(long value, int count)
    {
        for (int k = count - 1; k >= 0; k--) _bits.Add(((value >> k) & 1) == 1);
        return this;
    }

    public byte[] Bytes()
    {
        var bytes = new byte[(_bits.Count + 7) / 8];
        for (int i = 0; i < _bits.Count; i++)
            if (_bits[i]) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
        return bytes;
    }
}
