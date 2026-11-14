using System.Buffers.Binary;
using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

// RÉFÉRENCE — ne pas modifier.
//
// AviIndex de DataMosher avant les lectures par ByteView (feat/buffer-lot0,
// e21416e), recopié tel quel (spec dataglitchcore-buffer, §13.1) : la
// lecture par fenêtres doit trouver exactement les mêmes frames, ou refuser
// le fichier avec le même message. Seule son entrée change : les octets du
// fichier au lieu du FileBuffer.

// Depuis DataGlitchCore 0.4.0, les chunks RIFF et les frames portent des
// offsets long : seules des conversions en int, sans effet sous 2 Gio, ont
// été ajoutées pour que la copie compile.

internal static class ReferenceAviIndex
{
    /// <summary>Bit AVIIF_KEYFRAME d'un enregistrement idx1 — partagé avec
    /// <see cref="AviWriter"/>, qui doit reconstruire les mêmes drapeaux.</summary>
    private const uint AviifKeyframe = 0x10;
    private static readonly byte[] VopStartCode = [0x00, 0x00, 0x01, 0xB6];

    public static IReadOnlyList<VideoFrame> Parse(ReadOnlySpan<byte> data)
    {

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
        int moviFourCcPos = (int)moviList.Start + 8;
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

        var frames = new List<VideoFrame>(videoChunks.Count);
        for (int i = 0; i < videoChunks.Count; i++)
        {
            var chunk = videoChunks[i];
            if (!keyframeByOffset.TryGetValue((int)chunk.Start, out bool idxKeyframe))
            {
                throw new AviFormatException(
                    $"Le chunk vidéo à l'offset {chunk.Start} n'a pas d'entrée correspondante dans 'idx1'.");
            }

            var payload = data.Slice((int)chunk.DataStart, (int)chunk.DataSize);
            var vop = ReadVop(payload)
                ?? throw new AviFormatException($"Frame {i} (offset {chunk.Start}) : aucun en-tête VOP (00 00 01 B6) trouvé.");
            var (vopType, vopOffset) = vop;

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

            frames.Add(new VideoFrame(i, chunk.Start, (int)chunk.DataSize, IsKeyframe: vopKeyframe, Type: vopType, VopOffset: vopOffset));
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
    public static double ReadFrameRate(ReadOnlySpan<byte> data)
    {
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

        uint microSecPerFrame = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
            data.Slice((int)avih.DataStart, 4));

        return microSecPerFrame == 0 ? FallbackFps : 1_000_000.0 / microSecPerFrame;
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
    private static Dictionary<int, bool> ParseIdx1(ReadOnlySpan<byte> data, RiffChunk idx1, int moviFourCcPos)
    {
        if (idx1.DataSize % 16 != 0)
            throw new AviFormatException($"'idx1' a une taille ({idx1.DataSize}) qui n'est pas un multiple de 16.");

        var result = new Dictionary<int, bool>();
        int count = (int)(idx1.DataSize / 16);
        for (int i = 0; i < count; i++)
        {
            var record = data.Slice((int)idx1.DataStart + i * 16, 16);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(4, 4));
            uint relOffset = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(8, 4));

            long absolute = (long)moviFourCcPos + relOffset;
            if (absolute < 0 || absolute > data.Length)
            {
                throw new AviFormatException(
                    $"Entrée idx1 #{i} : offset relatif {relOffset} donne un offset absolu ({absolute}) hors du fichier.");
            }

            result[(int)absolute] = (flags & AviifKeyframe) != 0;
        }
        return result;
    }

    /// <summary>Cherche le code de démarrage VOP dans le payload et lit son
    /// type — renvoie aussi l'offset auquel il a été trouvé (0 pour une
    /// P-frame ordinaire, positif pour une I-frame précédée des en-têtes
    /// VOL/VOS), dont <see cref="VideoFrame.VopOffset"/> a besoin pour
    /// savoir jusqu'où protéger le début du payload.</summary>
    private static (FrameType Type, int Offset)? ReadVop(ReadOnlySpan<byte> payload)
    {
        int idx = payload.IndexOf(VopStartCode);
        if (idx < 0 || idx + 4 >= payload.Length) return null;
        byte codingByte = payload[idx + 4];
        int codingType = (codingByte >> 6) & 0b11;
        return ((FrameType)codingType, idx);
    }
}
