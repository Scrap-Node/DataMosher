using System.Buffers.Binary;
using DataGlitchCore.Core;

namespace DataMosher.Core;

/// <summary>Type MPEG-4 (vop_coding_type) d'une frame — mêmes valeurs
/// numériques que les 2 bits lus après le code de démarrage VOP.</summary>
public enum FrameType
{
    I = 0,
    P = 1,
    B = 2,
    S = 3,
}

/// <summary>Une frame vidéo repérée dans le conteneur AVI.</summary>
/// <param name="Number">Position dans l'ordre du flux vidéo (0-based).</param>
/// <param name="Offset">Offset, dans le fichier, du tout premier octet du
/// chunk (son FourCC, ex. "00dc").</param>
/// <param name="Length">Taille de la charge utile du chunk, entête de 8
/// octets exclue.</param>
/// <param name="IsKeyframe">Vrai pour une I-frame. N'est renvoyé par
/// <see cref="AviIndex.Parse"/> qu'une fois vérifié d'accord entre le
/// drapeau idx1 et le type VOP — jamais l'un sans l'autre.</param>
/// <param name="Type">Type MPEG-4 de la frame (VOP coding type).</param>
/// <param name="VopOffset">Offset, DANS LE PAYLOAD (pas dans le fichier), du
/// code de démarrage VOP (00 00 01 B6) — 0 pour une P-frame, mais
/// significativement positif pour une I-frame (précédée des en-têtes VOL/VOS).
/// Aucune valeur par défaut : un 0 implicite voudrait dire "aucun préfixe à
/// protéger", exactement la catastrophe pour une I-frame — voir
/// <see cref="DestroyableStart"/>, la raison d'être de ce champ.</param>
public sealed record VideoFrame(int Number, long Offset, int Length, bool IsKeyframe, FrameType Type, int VopOffset)
{
    /// <summary>Octets de code de démarrage (4) + octets d'en-tête VOP (4)
    /// à protéger après <see cref="VopOffset"/> — au-delà du seul
    /// vop_coding_type (qui tient dans le premier de ces 4 octets),
    /// modulo_time_base/vop_coded/vop_quant/vop_fcode_forward sont juste
    /// après : un vop_coded corrompu à 0 fait sauter la frame entière au
    /// décodage (donc moins de frames en sortie qu'attendu), un vop_quant
    /// corrompu la transforme en bruit plutôt que la bavure macrobloc
    /// recherchée. Mesuré nécessaire par test, pas supposé — voir
    /// AviRegionsTests. C'est le minimum : voir <see cref="HeaderGuard"/>.</summary>
    public const int VopHeaderGuard = 8;

    /// <summary>
    /// Octets protégés après <see cref="VopOffset"/> : <see cref="VopHeaderGuard"/>,
    /// ou tout l'en-tête VOP s'il est plus long. Il l'est quand la base de
    /// temps est fine : à 30000/1001, vop_time_increment s'écrit sur 15 bits et
    /// l'en-tête d'une P-frame déborde sur le 9e octet, jusqu'au bout de
    /// vop_fcode_forward ; une passe qui le mettait à 0 faisait jeter la frame
    /// au décodage. <see cref="AviIndex.Parse(ByteView)"/> le mesure frame par
    /// frame ; sans VOL lisible, il reste à <see cref="VopHeaderGuard"/>.
    /// </summary>
    public int HeaderGuard { get; init; } = VopHeaderGuard;

    /// <summary>Offset du premier octet de charge utile (après l'entête de
    /// 8 octets du chunk).</summary>
    public long PayloadStart => Offset + 8;

    /// <summary>Premier octet réellement destructible sans risquer de
    /// perturber le ré-analyse RIFF/idx1/VOP du fichier — voir la preuve
    /// dans le plan (§3, "Construire le masque depuis l'AVI").</summary>
    public long DestroyableStart => PayloadStart + VopOffset + HeaderGuard;

    /// <summary>Longueur de la zone destructible — PEUT ÊTRE NÉGATIVE OU
    /// NULLE pour une frame trop courte pour porter le préfixe protégé
    /// (typiquement une I-frame minuscule) : à l'appelant de l'écarter,
    /// voir <see cref="AviRegions.Build"/>.</summary>
    public int DestroyableLength => Length - VopOffset - HeaderGuard;
}

/// <summary>
/// La base de temps du flux vidéo, telle que son "strh" la déclare : une frame
/// dure <see cref="Scale"/>/<see cref="Rate"/> seconde, et le flux commence à
/// <see cref="Start"/> frames. C'est elle que ffmpeg suit pour les timestamps,
/// pas la cadence arrondie à la microseconde d'"avih" : à 29,97 im/s, celle-ci
/// dérive d'un quart de frame vers la 25 000e.
/// </summary>
public sealed record AviTimeBase(uint Scale, uint Rate, uint Start)
{
    /// <summary>
    /// ffmpeg se positionne sur une frame par son temps : seulement quand le
    /// flux commence à 0, comme tous ceux que l'import écrit.
    /// </summary>
    public bool CanSeek => Start == 0;

    /// <summary>Le temps, en secondes, d'une position du flux comptée en frames depuis son début.</summary>
    public double SecondsAt(double frames) => (Start + frames) * Scale / Rate;
}

/// <summary>Cadence d'"avih" et base de temps du flux vidéo (null si son "strh" n'en dit rien d'utilisable).</summary>
public sealed record AviTiming(double FramesPerSecond, AviTimeBase? TimeBase);

public sealed class AviFormatException : Exception
{
    public AviFormatException(string message) : base(message) { }
    public AviFormatException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Construit l'index des frames vidéo d'un AVI/MPEG-4 Part 2 (Xvid/DivX) à
/// partir de <see cref="Riff.Walk"/>. Le type de chaque frame est croisé par
/// deux méthodes indépendantes — le drapeau AVIIF_KEYFRAME de "idx1" et
/// l'en-tête VOP MPEG-4 dans les octets de la frame elle-même — validées
/// concordantes empiriquement sur des fichiers produits par ffmpeg (voir le
/// plan). Un désaccord, ou toute structure que v1 ne sait pas traiter
/// proprement (AVIX/OpenDML, B/S-frames, plusieurs flux vidéo, idx1
/// absent...), fait échouer <see cref="Parse"/> avec un message explicite
/// plutôt que de produire un résultat silencieusement faux — cf. le risque
/// "diversité des AVI réels" du plan : détecter et refuser proprement,
/// jamais deviner.
/// </summary>
public static class AviIndex
{
    /// <summary>Bit AVIIF_KEYFRAME d'un enregistrement idx1 — partagé avec
    /// <see cref="AviWriter"/>, qui doit reconstruire les mêmes drapeaux.</summary>
    internal const uint AviifKeyframe = 0x10;
    private static readonly byte[] VopStartCode = [0x00, 0x00, 0x01, 0xB6];

    /// <summary>Les frames de l'état courant du buffer.</summary>
    public static IReadOnlyList<VideoFrame> Parse(FileBuffer buffer) => Parse(buffer.Current);

    /// <summary>
    /// Les frames d'un état du fichier. Seuls sont lus les en-têtes de chunk,
    /// l'index "idx1" et le début de chaque frame, jusqu'à son en-tête VOP :
    /// jamais le fichier entier.
    /// </summary>
    public static IReadOnlyList<VideoFrame> Parse(ByteView data) => Parse(data, headers: null);

    /// <summary>
    /// <see cref="Parse(ByteView)"/>, qui range aussi dans <paramref name="headers"/>
    /// l'en-tête VOP lu pour chaque frame (null s'il n'a pas pu l'être) : de
    /// quoi le comparer à ce que lit le décodeur de ffmpeg.
    /// </summary>
    internal static IReadOnlyList<VideoFrame> Parse(ByteView data, List<VopHeader?>? headers)
    {
        ArgumentNullException.ThrowIfNull(data);

        IReadOnlyList<RiffChunk> chunks;
        try
        {
            chunks = Riff.Walk(data, 0, data.Length);
        }
        catch (RiffFormatException ex)
        {
            throw new AviFormatException($"Structure RIFF invalide : {ex.Message}", ex);
        }

        var root = chunks.Count > 0 ? chunks[0] : null;
        if (root is null || root.Id != "RIFF" || root.ListType != "AVI ")
            throw new AviFormatException("Pas un fichier RIFF/AVI.");

        // OpenDML (AVI multi-segments, > 2 Go) s'annonce par un LIST "AVIX"
        // en tête — hors périmètre v1. Riff.Walk lèverait de toute façon en
        // tentant de lire des tailles hors de portée d'un int, mais autant
        // le détecter explicitement pour un message clair plutôt qu'une
        // erreur RIFF générique.
        if (chunks.Any(c => c.ListType == "AVIX"))
            throw new AviFormatException("AVI OpenDML (multi-segments) non pris en charge.");

        var moviList = chunks.FirstOrDefault(c => c.ListType == "movi")
            ?? throw new AviFormatException("Aucun LIST 'movi' trouvé.");

        var idx1 = chunks.FirstOrDefault(c => c.Id == "idx1")
            ?? throw new AviFormatException(
                "Aucun chunk 'idx1' trouvé — index requis pour repérer les I-frames sans décoder tout le flux.");

        // dwOffset dans idx1 est mesuré depuis le FourCC "movi" lui-même
        // (moviList.Start + 8), PAS depuis le premier octet de données :
        // convention vérifiée empiriquement sur des fichiers produits par
        // ffmpeg (décalage classique de 4 octets), pas supposée depuis la
        // documentation historique — ambiguë sur ce point précis.
        long moviFourCcPos = moviList.Start + 8;
        var keyframeByOffset = ParseIdx1(data, idx1, moviFourCcPos);

        // Chunks de données vidéo : FourCC "##dc" (compressé) ou "##db" (non
        // compressé), où ## est l'indice de flux en 2 chiffres hex. Repérés
        // sur l'ensemble du parcours, pas seulement les enfants directs de
        // movi : un AVI ancien style entrelace parfois ses chunks sous des
        // LIST "rec ", que Riff.Walk aplatit déjà en profondeur.
        var videoChunks = chunks.Where(IsVideoDataChunk).ToList();
        if (videoChunks.Count == 0)
            throw new AviFormatException("Aucun chunk de données vidéo (\"##dc\"/\"##db\") trouvé sous 'movi'.");

        string streamPrefix = videoChunks[0].Id[..2];
        if (videoChunks.Any(c => c.Id[..2] != streamPrefix))
        {
            throw new AviFormatException(
                "Plusieurs flux vidéo détectés dans 'movi' — non pris en charge (v1 suppose un seul flux vidéo).");
        }

        // L'en-tête VOL en vigueur, qui fixe la longueur des en-têtes VOP : celui
        // du "strf" s'il y en a un, puis celui que chaque I-frame répète devant
        // son VOP (c'est là que ffmpeg l'écrit dans un AVI).
        var vol = ReadGlobalVol(data, chunks);

        var frames = new List<VideoFrame>(videoChunks.Count);
        for (int i = 0; i < videoChunks.Count; i++)
        {
            var chunk = videoChunks[i];
            if (!keyframeByOffset.TryGetValue(chunk.Start, out bool idxKeyframe))
            {
                throw new AviFormatException(
                    $"Le chunk vidéo à l'offset {chunk.Start} n'a pas d'entrée correspondante dans 'idx1'.");
            }

            // un chunk vidéo de plus de 2 Gio n'existe pas sans OpenDML, refusé plus haut
            var vop = ReadVop(data, chunk.DataStart, (int)chunk.DataSize, ref vol)
                ?? throw new AviFormatException($"Frame {i} (offset {chunk.Start}) : aucun en-tête VOP (00 00 01 B6) trouvé.");
            var (vopType, vopOffset, header) = vop;

            bool vopKeyframe = vopType == FrameType.I;
            if (vopKeyframe != idxKeyframe)
            {
                throw new AviFormatException(
                    $"Frame {i} (offset {chunk.Start}) : désaccord entre le drapeau AVIIF_KEYFRAME de idx1 " +
                    $"({(idxKeyframe ? "keyframe" : "non-keyframe")}) et le type VOP ({vopType}) — fichier atypique.");
            }
            if (vopType is FrameType.B or FrameType.S)
            {
                throw new AviFormatException(
                    $"Frame {i} (offset {chunk.Start}) : type {vopType} non pris en charge en v1 (I/P uniquement).");
            }

            frames.Add(new VideoFrame(i, chunk.Start, (int)chunk.DataSize, IsKeyframe: vopKeyframe, Type: vopType, VopOffset: vopOffset)
            {
                HeaderGuard = header is null
                    ? VideoFrame.VopHeaderGuard
                    : Math.Max(VideoFrame.VopHeaderGuard, (header.Bits + 7) / 8),
            });
            headers?.Add(header);
        }

        return frames;
    }

    /// <summary>Repli si <c>dwMicroSecPerFrame</c> est nul — jamais rencontré
    /// sur un fichier produit par ffmpeg, mais un AVI écrit à la main
    /// pourrait laisser le champ à 0 (division par zéro sinon).</summary>
    private const double FallbackFps = 25.0;

    /// <summary>
    /// Cadence du flux vidéo, lue dans <c>avih.dwMicroSecPerFrame</c> (les 4
    /// premiers octets de la charge utile du chunk "avih" — même chunk et
    /// même convention d'offset que <see cref="AviWriter"/>, qui y patche
    /// <c>dwTotalFrames</c> à <c>DataStart + 16</c>). Mesuré sur fixture :
    /// 40000 µs/frame → 25,000 fps exactement, donc pas besoin d'un
    /// aller-retour <c>ffprobe</c> pour une valeur déjà dans le fichier.
    /// </summary>
    public static double ReadFrameRate(FileBuffer buffer) => ReadFrameRate(buffer.Current);

    /// <inheritdoc cref="ReadFrameRate(FileBuffer)"/>
    public static double ReadFrameRate(ByteView data)
    {
        ArgumentNullException.ThrowIfNull(data);
        IReadOnlyList<RiffChunk> chunks;
        try
        {
            chunks = Riff.Walk(data, 0, data.Length);
        }
        catch (RiffFormatException ex)
        {
            throw new AviFormatException($"Structure RIFF invalide : {ex.Message}", ex);
        }

        var avih = chunks.FirstOrDefault(c => c.Id == "avih")
            ?? throw new AviFormatException("Aucun chunk 'avih' trouvé.");

        Span<byte> field = stackalloc byte[4];
        data.Read(avih.DataStart, field);
        uint microSecPerFrame = BinaryPrimitives.ReadUInt32LittleEndian(field);

        return microSecPerFrame == 0 ? FallbackFps : 1_000_000.0 / microSecPerFrame;
    }

    /// <summary>
    /// La cadence d'<see cref="ReadFrameRate(ByteView)"/> et la base de temps
    /// exacte du flux vidéo, en un seul parcours du fichier.
    /// </summary>
    /// <exception cref="AviFormatException">Pas de chunk "avih".</exception>
    public static AviTiming ReadTiming(FileBuffer buffer) => ReadTiming(buffer.Current);

    /// <inheritdoc cref="ReadTiming(FileBuffer)"/>
    public static AviTiming ReadTiming(ByteView data)
    {
        ArgumentNullException.ThrowIfNull(data);
        IReadOnlyList<RiffChunk> chunks;
        try
        {
            chunks = Riff.Walk(data, 0, data.Length);
        }
        catch (RiffFormatException ex)
        {
            throw new AviFormatException($"Structure RIFF invalide : {ex.Message}", ex);
        }

        var avih = chunks.FirstOrDefault(c => c.Id == "avih")
            ?? throw new AviFormatException("Aucun chunk 'avih' trouvé.");
        Span<byte> field = stackalloc byte[4];
        data.Read(avih.DataStart, field);
        uint microSecPerFrame = BinaryPrimitives.ReadUInt32LittleEndian(field);
        double fps = microSecPerFrame == 0 ? FallbackFps : 1_000_000.0 / microSecPerFrame;

        // strh : fccType (0), …, dwScale (20), dwRate (24), dwStart (28)
        AviTimeBase? timeBase = null;
        Span<byte> strh = stackalloc byte[32];
        foreach (var c in chunks)
        {
            if (c.Id != "strh" || c.DataSize < 32) continue;
            data.Read(c.DataStart, strh);
            if (!strh[..4].SequenceEqual("vids"u8)) continue;
            uint scale = BinaryPrimitives.ReadUInt32LittleEndian(strh[20..]);
            uint rate = BinaryPrimitives.ReadUInt32LittleEndian(strh[24..]);
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(strh[28..]);
            if (scale > 0 && rate > 0) timeBase = new AviTimeBase(scale, rate, start);
            break;
        }
        return new AviTiming(fps, timeBase);
    }

    private static bool IsVideoDataChunk(RiffChunk c) =>
        c.ListType is null && c.Id.Length == 4 &&
        IsHexDigit(c.Id[0]) && IsHexDigit(c.Id[1]) &&
        c.Id[2..] is "dc" or "db";

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    /// <summary>Drapeau AVIIF_KEYFRAME de chaque enregistrement idx1 (16
    /// octets : FourCC, drapeaux, offset, taille), indexé par l'offset
    /// ABSOLU — dans le fichier — du chunk qu'il décrit.</summary>
    private static Dictionary<long, bool> ParseIdx1(ByteView data, RiffChunk idx1, long moviFourCcPos)
    {
        if (idx1.DataSize % 16 != 0)
            throw new AviFormatException($"'idx1' a une taille ({idx1.DataSize}) qui n'est pas un multiple de 16.");

        var result = new Dictionary<long, bool>();
        int count = (int)(idx1.DataSize / 16);
        // lu par paquets de 4 096 entrées (64 Kio), l'index ayant une entrée par chunk
        var block = new byte[16 * Math.Min(count, 4096)];
        for (int i = 0; i < count; i++)
        {
            int inBlock = i % 4096;
            if (inBlock == 0) data.Read(idx1.DataStart + (long)i * 16, block.AsSpan(0, 16 * Math.Min(count - i, 4096)));
            var record = block.AsSpan(inBlock * 16, 16);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(4, 4));
            uint relOffset = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(8, 4));

            long absolute = (long)moviFourCcPos + relOffset;
            if (absolute < 0 || absolute > data.Length)
            {
                throw new AviFormatException(
                    $"Entrée idx1 #{i} : offset relatif {relOffset} donne un offset absolu ({absolute}) hors du fichier.");
            }

            result[absolute] = (flags & AviifKeyframe) != 0;
        }
        return result;
    }

    /// <summary>Cherche le code de démarrage VOP dans le payload et lit son
    /// type — renvoie aussi l'offset auquel il a été trouvé (0 pour une
    /// P-frame ordinaire, positif pour une I-frame précédée des en-têtes
    /// VOL/VOS), dont <see cref="VideoFrame.VopOffset"/> a besoin pour
    /// savoir jusqu'où protéger le début du payload. Et l'en-tête VOP lu
    /// d'après <paramref name="vol"/>, dont dépend <see cref="VideoFrame.HeaderGuard"/>
    /// (null sans VOL lisible) ; un en-tête VOL devant le VOP remplace <paramref name="vol"/>.</summary>
    private static (FrameType Type, int Offset, VopHeader? Header)? ReadVop(
        ByteView data, long payloadStart, int payloadLength, ref VolHeader? vol)
    {
        int idx = IndexOfVop(data, payloadStart, payloadLength);
        if (idx < 0 || idx + 4 >= payloadLength) return null;

        // en une lecture : ce qui précède le VOP (le VOL d'une I-frame), puis l'en-tête VOP
        int prefix = Math.Min(idx, VopSearchWindow);
        int count = Math.Min(payloadLength - (idx - prefix), prefix + 4 + Mpeg4Headers.VopHeaderWindow);
        Span<byte> bytes = count <= 256 ? stackalloc byte[count] : new byte[count];
        data.Read(payloadStart + idx - prefix, bytes);

        var before = bytes[..prefix];
        if (Mpeg4Headers.HasVol(before)) vol = Mpeg4Headers.ParseVol(before);
        var header = vol is null ? null : Mpeg4Headers.ParseVop(bytes[prefix..], vol);

        int codingType = (bytes[prefix + 4] >> 6) & 0b11;
        return ((FrameType)codingType, idx, header);
    }

    /// <summary>
    /// L'en-tête VOL global d'un AVI, que certains encodeurs rangent dans le
    /// "strf" du flux vidéo, après son BITMAPINFOHEADER (40 octets) ; null
    /// s'il n'y en a pas, ce qui est le cas des AVI de ffmpeg.
    /// </summary>
    private static VolHeader? ReadGlobalVol(ByteView data, IReadOnlyList<RiffChunk> chunks)
    {
        Span<byte> type = stackalloc byte[4];
        for (int i = 0; i + 1 < chunks.Count; i++)
        {
            if (chunks[i].Id != "strh" || chunks[i].DataSize < 4) continue;
            data.Read(chunks[i].DataStart, type);
            if (!type.SequenceEqual("vids"u8)) continue;

            var strf = chunks[i + 1];
            long available = Math.Min(strf.DataSize, data.Length - strf.DataStart) - 40;
            if (strf.Id != "strf" || available <= 0) return null;
            var extra = new byte[(int)Math.Min(available, VopSearchWindow)];
            data.Read(strf.DataStart + 40, extra);
            return Mpeg4Headers.ParseVol(extra);
        }
        return null;
    }

    /// <summary>Taille des lectures qui cherchent l'en-tête VOP : il est au tout début d'une
    /// P-frame, et après quelques dizaines d'octets d'en-têtes VOL/VOS pour une I-frame.</summary>
    internal const int VopSearchWindow = 4096;

    /// <summary>
    /// Première position du code de démarrage VOP dans la charge utile, ou -1 :
    /// la même que <c>IndexOf</c> sur toute la charge utile, en ne la lisant que
    /// jusqu'au code, par fenêtres qui se chevauchent de 3 octets.
    /// </summary>
    internal static int IndexOfVop(ByteView data, long payloadStart, int payloadLength)
    {
        int overlap = VopStartCode.Length - 1;
        var window = new byte[Math.Min(payloadLength, VopSearchWindow)];
        for (int from = 0; from < payloadLength;)
        {
            int n = Math.Min(window.Length, payloadLength - from);
            data.Read(payloadStart + from, window.AsSpan(0, n));
            int at = window.AsSpan(0, n).IndexOf(VopStartCode);
            if (at >= 0) return from + at;
            if (from + n >= payloadLength) break;
            from += Math.Max(1, n - overlap);
        }
        return -1;
    }
}
