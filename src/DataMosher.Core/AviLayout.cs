using System.Text;
using DataGlitchCore.Core;

namespace DataMosher.Core;

/// <summary>
/// La structure d'un AVI telle que <see cref="AviWriter"/> la recopie et la
/// corrige : où sont "movi", "idx1", "avih" et le "strh" vidéo, et ses frames.
///
/// Relevée une fois, à l'import, elle reste vraie tant que le fichier ne
/// change que par des passes de destruction : leur masque
/// (<see cref="AviRegions"/>) ne touche jamais aux en-têtes, à l'index ni aux
/// en-têtes VOP. Le rendu n'a alors plus à relire ces milliers de petits
/// morceaux à travers les couches du buffer, ce qui coûtait plusieurs secondes
/// par rendu sur une longue vidéo à 20 passes.
/// </summary>
public sealed class AviLayout
{
    private AviLayout(
        long length, long moviStart, long moviNextStart, long idx1Start, long idx1NextStart,
        long avihDataStart, long videoStrhDataStart, IReadOnlyList<VideoFrame> frames)
    {
        Length = length;
        MoviStart = moviStart;
        MoviNextStart = moviNextStart;
        Idx1Start = idx1Start;
        Idx1NextStart = idx1NextStart;
        AvihDataStart = avihDataStart;
        VideoStrhDataStart = videoStrhDataStart;
        Frames = frames;
    }

    /// <summary>Taille du fichier, qu'une passe ne change jamais.</summary>
    public long Length { get; }

    /// <summary>Les frames, telles qu'<see cref="AviIndex.Parse(FileBuffer)"/> les a rendues.</summary>
    public IReadOnlyList<VideoFrame> Frames { get; }

    internal long MoviStart { get; }
    internal long MoviNextStart { get; }
    internal long Idx1Start { get; }
    internal long Idx1NextStart { get; }
    internal long AvihDataStart { get; }
    internal long VideoStrhDataStart { get; }

    /// <summary>
    /// Relève la structure de <paramref name="source"/>, avec les refus du
    /// rendu, dans le même ordre : pas de "movi", pas d'"idx1", pas
    /// d'"avih", une piste audio, pas de flux vidéo.
    /// </summary>
    /// <param name="source">Le fichier, de préférence avant toute passe : ses en-têtes s'y lisent sans couche.</param>
    /// <param name="frames">Ses frames, déjà indexées à l'import ; null pour les indexer ici.</param>
    /// <exception cref="AviFormatException">Structure AVI non prise en charge.</exception>
    public static AviLayout Read(FileBuffer source, IReadOnlyList<VideoFrame>? frames)
    {
        ArgumentNullException.ThrowIfNull(source);
        var data = source.Current;
        var chunks = Riff.Walk(data, 0, data.Length);

        var moviList = chunks.FirstOrDefault(c => c.ListType == "movi")
            ?? throw new AviFormatException("Aucun LIST 'movi' trouvé.");
        var idx1 = chunks.FirstOrDefault(c => c.Id == "idx1")
            ?? throw new AviFormatException("Aucun chunk 'idx1' trouvé.");
        var avih = chunks.FirstOrDefault(c => c.Id == "avih")
            ?? throw new AviFormatException("Aucun chunk 'avih' trouvé.");

        RiffChunk? videoStrh = null;
        bool hasAudio = false;
        foreach (var c in chunks)
        {
            if (c.Id != "strh") continue;
            string fccType = ReadFourCc(data, c.DataStart);
            if (fccType == "auds") hasAudio = true;
            else if (fccType == "vids") videoStrh ??= c;
        }
        if (hasAudio)
        {
            throw new AviFormatException(
                "Fichier avec piste audio : non pris en charge en v1 — la vidéo éditée se " +
                "désynchroniserait d'une piste audio laissée intacte.");
        }
        if (videoStrh is null)
            throw new AviFormatException("Aucun 'strh' de type 'vids' trouvé.");

        // Sans frames données, AviIndex.Parse (même validation croisée
        // idx1/VOP) plutôt qu'une liste potentiellement obsolète.
        frames ??= AviIndex.Parse(source);

        return new AviLayout(
            data.Length, moviList.Start, moviList.NextStart, idx1.Start, idx1.NextStart,
            avih.DataStart, videoStrh.DataStart, frames);
    }

    private static string ReadFourCc(ByteView data, long pos)
    {
        Span<byte> fourCc = stackalloc byte[4];
        data.Read(pos, fourCc);
        return Encoding.ASCII.GetString(fourCc);
    }
}
