using System.Buffers.Binary;
using System.Text;
using DataGlitchCore.Core;

namespace DataMosher.Core;

/// <summary>
/// Reconstruit un AVI complet en appliquant un <see cref="MoshScript"/> au
/// buffer source. Stratégie délibérément conservatrice : tout ce qui n'est
/// pas explicitement compris (JUNK, INFO, vprp, en-têtes de flux...) est
/// recopié OCTET POUR OCTET depuis l'original, à sa place d'origine — seuls
/// "movi" et "idx1" sont entièrement reconstruits, et seuls
/// <c>avih.dwTotalFrames</c>, le <c>dwLength</c> du flux vidéo et la taille
/// globale RIFF sont patchés en place. Comme tout ce qui précède "movi" n'est
/// jamais déplacé (même décalage qu'à l'origine), ces correctifs peuvent
/// cibler les mêmes offsets que ceux relevés dans le fichier source.
///
/// Toujours reconstruit à partir de <c>source.Current</c> (jamais d'un
/// instantané mis en cache) : si le databending par octets a déjà modifié le
/// buffer, c'est cette version-là qui est reconstruite — les deux couches se
/// composent (voir le plan).
/// </summary>
public static class AviWriter
{
    public static byte[] Render(FileBuffer source, MoshScript script)
    {
        var data = source.Current;
        var chunks = Riff.Walk(data, 0, data.Length);

        var moviList = chunks.FirstOrDefault(c => c.ListType == "movi")
            ?? throw new AviFormatException("Aucun LIST 'movi' trouvé.");
        var idx1 = chunks.FirstOrDefault(c => c.Id == "idx1")
            ?? throw new AviFormatException("Aucun chunk 'idx1' trouvé.");
        var avih = chunks.FirstOrDefault(c => c.Id == "avih")
            ?? throw new AviFormatException("Aucun chunk 'avih' trouvé.");

        // Boucles explicites plutôt que du LINQ ici : "data" est un
        // ReadOnlySpan<byte> (ref struct), qu'un lambda ne peut pas capturer.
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

        // Réutilise AviIndex.Parse (même validation croisée idx1/VOP) plutôt
        // que de faire confiance à une liste de frames fournie par
        // l'appelant, potentiellement obsolète si le buffer a changé depuis.
        var frames = AviIndex.Parse(source);

        var outputs = BuildOutputSequence(frames, script.EffectivePlan());
        if (outputs.Count == 0)
            throw new InvalidOperationException("Le script supprime toutes les frames : rien à rendre.");

        var (moviChunk, idx1Records) = BuildMoviAndIndex(data, outputs);

        var idx1Chunk = new List<byte>();
        idx1Chunk.AddRange(Encoding.ASCII.GetBytes("idx1"));
        idx1Chunk.AddRange(BitConverter.GetBytes((uint)idx1Records.Count));
        idx1Chunk.AddRange(idx1Records);
        if (idx1Records.Count % 2 != 0) idx1Chunk.Add(0);

        // Assemblage : tout avant "movi" (inchangé), le nouveau "movi", ce
        // qu'il y avait entre l'ancien "movi" et l'ancien "idx1" (rare, mais
        // générique plutôt que supposé vide), le nouveau "idx1", puis tout
        // ce qui suivait l'ancien "idx1" (rare aussi).
        var output = new List<byte>(data.Length);
        output.AddRange(data[..moviList.Start].ToArray());
        output.AddRange(moviChunk);
        output.AddRange(data[moviList.NextStart..idx1.Start].ToArray());
        output.AddRange(idx1Chunk);
        output.AddRange(data[idx1.NextStart..].ToArray());

        var result = output.ToArray();

        // avih et le strh vidéo sont tous les deux avant "movi", jamais
        // déplacés par cet assemblage : leurs offsets dans "data" restent
        // valides dans "result".
        PatchUInt32(result, avih.DataStart + 16, (uint)outputs.Count);      // avih.dwTotalFrames
        PatchUInt32(result, videoStrh.DataStart + 32, (uint)outputs.Count); // strh.dwLength
        PatchUInt32(result, 4, (uint)(result.Length - 8));                 // taille RIFF globale

        return result;
    }

    /// <summary>Numéros de frame D'ORIGINE, dans l'ORDRE DE SORTIE — une
    /// entrée par chunk qui apparaîtra réellement dans le rendu (les frames
    /// supprimées n'y figurent pas, les frames dupliquées y figurent
    /// plusieurs fois). Sert à faire correspondre une position dans le
    /// fichier moshé à la frame d'origine qu'elle représente (aperçu à la
    /// tête de lecture côté UI) sans reconstruire tout le fichier pour le
    /// savoir.</summary>
    public static IReadOnlyList<int> MapToOutputFrameNumbers(IReadOnlyList<VideoFrame> frames, MoshScript script) =>
        Fold(frames, script.EffectivePlan(), f => f.Number);

    /// <summary>
    /// Indice, dans la séquence de SORTIE, de la frame qui joue à la position
    /// de <paramref name="frameNumber"/> une fois le script appliqué.
    ///
    /// Le cas qui compte est celui d'une frame SUPPRIMÉE : supprimer décale
    /// tout ce qui suit vers la gauche, ça ne fige pas la frame précédente.
    /// Ce qui joue alors à cette position est la première frame SURVIVANTE
    /// qui suit — précisément celle que le décodeur reconstruit sur une
    /// référence devenue fausse, donc **celle qui porte la bavure**. Renvoyer
    /// la frame d'avant (l'implémentation initiale) montrait une image
    /// rigoureusement identique à l'originale : le datamoshing semblait ne
    /// pas s'appliquer alors que le rendu était correct depuis le début.
    ///
    /// <paramref name="mapped"/> est croissant par construction
    /// (<see cref="MapToOutputFrameNumbers"/> déroule les frames dans
    /// l'ordre), donc le premier indice dont la source est ≥
    /// <paramref name="frameNumber"/> couvre d'un seul coup les deux cas :
    /// frame conservée (sa propre première occurrence) et frame supprimée
    /// (celle qui prend sa place).
    /// </summary>
    /// <returns>-1 si la sortie est vide ; sinon un indice valide, borné au
    /// dernier quand tout ce qui suit a été supprimé.</returns>
    public static int FindOutputIndex(IReadOnlyList<int> mapped, int frameNumber)
    {
        if (mapped.Count == 0) return -1;
        for (int i = 0; i < mapped.Count; i++)
            if (mapped[i] >= frameNumber) return i;
        return mapped.Count - 1;
    }

    /// <summary>Déroule le plan effectif sur la liste de frames d'origine,
    /// dans l'ordre : chaque frame produit 0 (supprimée), 1 (inchangée) ou
    /// N (dupliquée ×N) occurrences dans la sortie.</summary>
    private static List<VideoFrame> BuildOutputSequence(
        IReadOnlyList<VideoFrame> frames, IReadOnlyDictionary<int, MoshOperation> plan) =>
        Fold(frames, plan, f => f);

    private static List<T> Fold<T>(
        IReadOnlyList<VideoFrame> frames, IReadOnlyDictionary<int, MoshOperation> plan, Func<VideoFrame, T> select)
    {
        var result = new List<T>(frames.Count);
        foreach (var frame in frames)
        {
            if (plan.TryGetValue(frame.Number, out var op))
            {
                switch (op)
                {
                    case DeleteFrame:
                        continue;
                    case DuplicateFrame dup:
                        for (int i = 0; i < dup.Times; i++) result.Add(select(frame));
                        continue;
                }
            }
            result.Add(select(frame));
        }
        return result;
    }

    /// <summary>Construit le chunk "LIST movi" complet (entête compris) et
    /// les enregistrements idx1 correspondants, un par chunk de sortie.</summary>
    private static (List<byte> MoviChunk, List<byte> Idx1Records) BuildMoviAndIndex(
        ReadOnlySpan<byte> data, List<VideoFrame> outputs)
    {
        var moviBody = new List<byte>();
        moviBody.AddRange(Encoding.ASCII.GetBytes("movi"));

        var idx1Records = new List<byte>();
        foreach (var frame in outputs)
        {
            // dwOffset dans idx1 est relatif au FourCC "movi" lui-même (pas
            // au premier octet de données) — convention vérifiée
            // empiriquement, voir AviIndex. moviBody.Count, au moment où ce
            // chunk commence, est déjà relatif à ce même FourCC puisqu'il
            // occupe les 4 premiers octets de moviBody.
            int chunkRelOffset = moviBody.Count;

            var payload = data.Slice(frame.PayloadStart, frame.Length);
            moviBody.AddRange(Encoding.ASCII.GetBytes("00dc"));
            moviBody.AddRange(BitConverter.GetBytes((uint)frame.Length));
            moviBody.AddRange(payload.ToArray());
            if (frame.Length % 2 != 0) moviBody.Add(0);

            idx1Records.AddRange(Encoding.ASCII.GetBytes("00dc"));
            idx1Records.AddRange(BitConverter.GetBytes(frame.IsKeyframe ? AviIndex.AviifKeyframe : 0u));
            idx1Records.AddRange(BitConverter.GetBytes((uint)chunkRelOffset));
            idx1Records.AddRange(BitConverter.GetBytes((uint)frame.Length));
        }

        var moviChunk = new List<byte>();
        moviChunk.AddRange(Encoding.ASCII.GetBytes("LIST"));
        moviChunk.AddRange(BitConverter.GetBytes((uint)moviBody.Count));
        moviChunk.AddRange(moviBody);
        if (moviBody.Count % 2 != 0) moviChunk.Add(0);

        return (moviChunk, idx1Records);
    }

    private static void PatchUInt32(byte[] buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset, 4), value);

    private static string ReadFourCc(ReadOnlySpan<byte> data, int pos) =>
        Encoding.ASCII.GetString(data.Slice(pos, 4));
}
