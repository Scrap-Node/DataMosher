namespace DataMosher.Core;

/// <summary>
/// Ce qu'un en-tête VOL (MPEG-4 Part 2, ISO/IEC 14496-2 §6.2.3) dit de la
/// longueur des en-têtes VOP qui le suivent.
/// </summary>
/// <param name="TimeIncrementBits">Bits de vop_time_increment : ceux qu'il faut
/// pour compter jusqu'à vop_time_increment_resolution - 1. 5 à 25 im/s, mais
/// 15 à 30000/1001 ou 24000/1001, et 16 à 60000/1001.</param>
/// <param name="Interlaced">Deux bits de plus dans chaque en-tête VOP.</param>
/// <param name="QuantPrecision">Bits de vop_quant : 5, sauf avec not_8_bit.</param>
internal sealed record VolHeader(int TimeIncrementBits, bool Interlaced, int QuantPrecision);

/// <summary>Les champs d'un en-tête VOP, et sa longueur.</summary>
/// <param name="Bits">Longueur de l'en-tête, code de démarrage (32 bits)
/// compris, jusqu'à son dernier champ : vop_fcode_forward pour une P-frame,
/// vop_quant pour une I-frame, vop_coded pour une VOP non codée.</param>
internal sealed record VopHeader(FrameType Type, int TimeIncrement, bool Coded, int Quant, int FCode, int Bits);

/// <summary>
/// Lecture des en-têtes MPEG-4 Part 2 dont dépend la garde d'une frame
/// (<see cref="VideoFrame.HeaderGuard"/>). Sur ce que le décodeur de ffmpeg
/// ne lit pas ou que DataMosher ne sait pas mesurer (forme non
/// rectangulaire, estimation de complexité, newpred, résolution réduite,
/// sprites), ou sur des octets abîmés, la réponse est null : la garde reste
/// alors celle d'avant, sans rien deviner.
/// </summary>
internal static class Mpeg4Headers
{
    /// <summary>Octets à lire après le code de démarrage VOP : l'en-tête le plus
    /// long tient en moins de 12 octets, sauf modulo_time_base démesuré.</summary>
    public const int VopHeaderWindow = 64;

    /// <summary>Vrai si les octets contiennent un code de démarrage VOL (00 00 01 20 à 2F).</summary>
    public static bool HasVol(ReadOnlySpan<byte> data) => IndexOfVol(data) >= 0;

    /// <summary>Le premier en-tête VOL des octets, ou null s'il n'y en a pas ou
    /// qu'il n'est pas lisible.</summary>
    public static VolHeader? ParseVol(ReadOnlySpan<byte> data)
    {
        int at = IndexOfVol(data);
        if (at < 0) return null;
        var r = new BitReader(data[(at + 4)..]);

        r.Skip(1); // random_accessible_vol
        int objectType = r.Read(8);
        // studio (0x0E, 0x0F) et échelonnable fin (0x12) ont une autre syntaxe
        if (objectType is 0x0E or 0x0F or 0x12) return null;
        int verId = 1;
        if (r.Read(1) == 1) // is_object_layer_identifier
        {
            verId = r.Read(4);
            r.Skip(3); // video_object_layer_priority
        }
        if (r.Read(4) == 0xF) r.Skip(16); // aspect_ratio_info étendu : par_width, par_height
        if (r.Read(1) == 1) // vol_control_parameters
        {
            r.Skip(3); // chroma_format, low_delay
            if (r.Read(1) == 1) r.Skip(79); // vbv_parameters, marqueurs compris
        }
        if (r.Read(2) != 0) return null; // video_object_layer_shape : rectangulaire seulement
        if (r.Read(1) != 1) return null;
        int resolution = r.Read(16); // vop_time_increment_resolution
        if (r.Read(1) != 1 || resolution <= 0) return null;
        int timeBits = TimeIncrementBits(resolution);
        if (r.Read(1) == 1) r.Skip(timeBits); // fixed_vop_rate : fixed_vop_time_increment
        r.Skip(1 + 13 + 1 + 13 + 1); // marqueurs, largeur et hauteur
        bool interlaced = r.Read(1) == 1;
        r.Skip(1); // obmc_disable
        if (r.Read(verId == 1 ? 1 : 2) != 0) return null; // sprite_enable : les S-VOP sont refusées de toute façon
        int quantPrecision = 5;
        if (r.Read(1) == 1) // not_8_bit
        {
            quantPrecision = r.Read(4);
            r.Skip(4); // bits_per_pixel
        }
        if (r.Read(1) == 1) // quant_type
        {
            if (r.Read(1) == 1) SkipQuantMatrix(ref r); // load_intra_quant_mat
            if (r.Read(1) == 1) SkipQuantMatrix(ref r); // load_nonintra_quant_mat
        }
        if (verId != 1) r.Skip(1); // quarter_sample
        if (r.Read(1) == 0) return null; // complexity_estimation_disable à 0 : en-têtes VOP à rallonge
        r.Skip(1); // resync_marker_disable
        if (r.Read(1) == 1) r.Skip(1); // data_partitioned : reversible_vlc
        if (verId != 1)
        {
            if (r.Read(1) == 1) return null; // newpred_enable
            if (r.Read(1) == 1) return null; // reduced_resolution_vop_enable
        }
        if (r.Overrun || quantPrecision is < 3 or > 9) return null;
        return new VolHeader(timeBits, interlaced, quantPrecision);
    }

    /// <summary>
    /// L'en-tête VOP qui commence au début des octets (00 00 01 B6), ou null
    /// si les octets ne le contiennent pas en entier ou contredisent le VOL
    /// (un marqueur à 0 : la longueur de vop_time_increment ne serait pas la bonne).
    /// </summary>
    public static VopHeader? ParseVop(ReadOnlySpan<byte> fromStartCode, VolHeader vol)
    {
        var r = new BitReader(fromStartCode);
        if (r.Read(32) != 0x1B6) return null;
        var type = (FrameType)r.Read(2);
        if (type is FrameType.S) return null;
        while (r.Read(1) == 1) { } // modulo_time_base (au-delà de la fin, Read rend 0)
        if (r.Read(1) != 1) return null;
        int increment = r.Read(vol.TimeIncrementBits);
        if (r.Read(1) != 1) return null;
        bool coded = r.Read(1) == 1;
        int quant = 0, fcode = 0;
        if (coded)
        {
            if (type == FrameType.P) r.Skip(1); // vop_rounding_type
            r.Skip(3); // intra_dc_vlc_thr
            if (vol.Interlaced) r.Skip(2); // top_field_first, alternate_vertical_scan_flag
            quant = r.Read(vol.QuantPrecision);
            if (type != FrameType.I) fcode = r.Read(3);
            if (type == FrameType.B) r.Skip(3); // vop_fcode_backward
        }
        return r.Overrun ? null : new VopHeader(type, increment, coded, quant, fcode, r.Position);
    }

    /// <summary>ceil(log2(resolution)), au moins 1 : comme le décodeur de ffmpeg.</summary>
    internal static int TimeIncrementBits(int resolution) =>
        resolution <= 1 ? 1 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(resolution - 1));

    private static void SkipQuantMatrix(ref BitReader r)
    {
        // jusqu'à 64 coefficients de 8 bits, la liste s'arrêtant au premier 0
        for (int i = 0; i < 64 && !r.Overrun; i++)
            if (r.Read(8) == 0) break;
    }

    private static ReadOnlySpan<byte> StartCodePrefix => [0x00, 0x00, 0x01];

    private static int IndexOfVol(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i + 4 <= data.Length; i++)
        {
            int at = data[i..].IndexOf(StartCodePrefix);
            if (at < 0 || i + at + 4 > data.Length) return -1;
            i += at;
            if ((data[i + 3] & 0xF0) == 0x20) return i;
        }
        return -1;
    }

    /// <summary>Lecture bit à bit, poids fort en tête ; lire au-delà de la fin
    /// rend des zéros et lève <see cref="Overrun"/>, sans exception.</summary>
    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int Position { get; private set; }

        public bool Overrun { get; private set; }

        public int Read(int count)
        {
            int value = 0;
            for (int k = 0; k < count; k++)
            {
                int bit = 0;
                if (Position < _data.Length * 8) bit = (_data[Position >> 3] >> (7 - (Position & 7))) & 1;
                else Overrun = true;
                value = (value << 1) | bit;
                Position++;
            }
            return value;
        }

        public void Skip(int count) => Read(count);
    }
}
