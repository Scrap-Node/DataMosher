using System.Globalization;

namespace DataMosher.Core;

/// <summary>
/// Extraction JPEG PAR LOT, en une seule passe de décodage — à ne pas
/// confondre avec <see cref="FfmpegThumbnails.ExtractFrameByIndexAsync"/>, qui
/// redécode depuis le début à CHAQUE appel (documenté et assumé pour une
/// vignette isolée). L'appeler en boucle pour peupler un clip de lecture
/// ferait N décodages complets d'un fichier qui peut compter des centaines de
/// frames — c'est exactement ce que cette classe évite.
///
/// L'invariant qui rend la lecture possible : le fichier n° i produit ICI est
/// la frame décodée n° i, exactement — vérifié empiriquement
/// (<c>ffprobe -count_frames</c> et le nombre de JPEG émis coïncident,
/// "-fps_mode passthrough" ne réordonne ni n'insère rien). Voir
/// <c>FfmpegFramesTests</c>, qui épingle ça croisé avec
/// <see cref="MoshSequence.Expand"/> plutôt qu'avec une
/// constante écrite à la main.
/// </summary>
public static class FfmpegFrames
{
    /// <summary>Largeur par défaut des JPEG extraits — mesurée : à 854 px de
    /// large et q:v 7, ~300 frames tiennent en ~7 Mo, largement dans le
    /// budget d'un clip de lecture servi en HTTP local.</summary>
    public const int DefaultScaleWidth = 854;

    /// <summary>
    /// Décode <paramref name="sourcePath"/> et écrit une image JPEG par frame
    /// décodée dans <paramref name="outputDirectory"/>, nommées "0.jpg",
    /// "1.jpg", … (indexation 0-based, alignée sur
    /// <see cref="VideoFrame.Number"/> et sur les indices de sortie de
    /// <see cref="MoshSequence.Expand"/> — pas de padding,
    /// pour que l'appelant HTTP construise le nom directement depuis
    /// l'indice sans connaître la largeur du champ). Renvoie le nombre de
    /// frames effectivement écrites.
    ///
    /// <paramref name="rangeStart"/>/<paramref name="rangeEndExclusive"/> —
    /// tous deux fournis ou tous deux omis — bornent les fichiers ÉCRITS à
    /// <c>[rangeStart, rangeEndExclusive)</c> (garde-fou volume du plan §7 :
    /// au-delà de ~1200 frames de sortie, seule une fenêtre autour de la
    /// tête de lecture est extraite). Ça ne réduit PAS le temps de décodage
    /// (mpeg4 doit décoder depuis le début pour résoudre les dépendances
    /// inter-frames), seulement le nombre de fichiers écrits sur disque —
    /// mesuré suffisant : décoder ~300 frames coûte 0,06 s, un clip
    /// nettement plus long resterait de l'ordre de la seconde, un coût
    /// ponctuel acceptable au clic sur "Lire".
    /// </summary>
    public static Task<int> ExtractAllAsync(
        FfmpegRunner runner, string sourcePath, string outputDirectory,
        int scaleWidth = DefaultScaleWidth, int quality = 7,
        int? rangeStart = null, int? rangeEndExclusive = null, CancellationToken ct = default)
    {
        if ((rangeStart is null) != (rangeEndExclusive is null))
            throw new ArgumentException("rangeStart et rangeEndExclusive doivent être fournis ensemble, ou omis ensemble.");
        return ExtractAsync(runner, [], sourcePath, outputDirectory, scaleWidth, quality, rangeStart, rangeEndExclusive, offset: 0, ct);
    }

    /// <summary>
    /// Les frames <c>[rangeStart, rangeEndExclusive)</c>, comme
    /// <see cref="ExtractAllAsync"/> avec une fenêtre, mais décodées depuis
    /// l'I-frame <paramref name="keyframeIndex"/> qui la précède au lieu du
    /// début du fichier : mêmes noms, mêmes octets. ffmpeg s'y positionne
    /// comme pour un aperçu (voir <see cref="FfmpegThumbnails.ExtractFrameFromKeyframeAsync"/>) ;
    /// pour un fichier sain seulement, comme la source importée.
    /// </summary>
    /// <param name="keyframeIndex">Une I-frame, au plus <paramref name="rangeStart"/> ; 0 décode depuis le début.</param>
    /// <param name="timeBase">La base de temps du flux (son "strh"), qui doit commencer à 0.</param>
    public static Task<int> ExtractRangeFromKeyframeAsync(
        FfmpegRunner runner, string sourcePath, string outputDirectory, int rangeStart, int rangeEndExclusive,
        int keyframeIndex, AviTimeBase timeBase, int scaleWidth = DefaultScaleWidth, int quality = 7, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(timeBase);
        ArgumentOutOfRangeException.ThrowIfNegative(keyframeIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keyframeIndex, rangeStart);
        if (!timeBase.CanSeek) throw new ArgumentException("Le flux ne commence pas à 0 : impossible de s'y positionner.", nameof(timeBase));
        string[] seek = keyframeIndex == 0
            ? []
            : ["-noaccurate_seek", "-ss", timeBase.SecondsAt(keyframeIndex + 0.25).ToString("0.000000", CultureInfo.InvariantCulture)];
        return ExtractAsync(runner, seek, sourcePath, outputDirectory, scaleWidth, quality, rangeStart, rangeEndExclusive, keyframeIndex, ct);
    }

    /// <param name="offset">Rang, dans le fichier, de la première frame décodée : l'I-frame où ffmpeg s'est positionné.</param>
    private static async Task<int> ExtractAsync(
        FfmpegRunner runner, string[] seek, string sourcePath, string outputDirectory, int scaleWidth, int quality,
        int? rangeStart, int? rangeEndExclusive, int offset, CancellationToken ct)
    {
        Directory.CreateDirectory(outputDirectory);

        string scaleFilter = $"scale='min({scaleWidth.ToString(CultureInfo.InvariantCulture)},iw)':-2";
        string startNumber = "0";
        string videoFilter = scaleFilter;
        string[] limit = [];

        if (rangeStart is { } start && rangeEndExclusive is { } endExclusive)
        {
            if (endExclusive <= start)
                throw new ArgumentOutOfRangeException(nameof(rangeEndExclusive), "La fenêtre doit être non vide.");
            // La virgule dans "between(n,a,b)" doit être échappée pour ne pas
            // être lue comme un séparateur ENTRE deux filtres du graphe. n
            // compte les frames décodées, depuis l'I-frame de départ.
            videoFilter = $"select='between(n\\,{(start - offset).ToString(CultureInfo.InvariantCulture)}\\,{(endExclusive - 1 - offset).ToString(CultureInfo.InvariantCulture)})',{scaleFilter}";
            startNumber = start.ToString(CultureInfo.InvariantCulture);
            // between est inclusif : la fenêtre fait endExclusive - start frames.
            // ffmpeg s'arrête à la dernière, au lieu de décoder jusqu'à la fin
            // du fichier pour n'en rien garder.
            limit = ["-frames:v", (endExclusive - start).ToString(CultureInfo.InvariantCulture)];
        }

        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        args.AddRange(seek);
        var result = await runner.RunFfmpegAsync(
        [
            .. args,
            "-i", sourcePath,
            "-vf", videoFilter,
            // passthrough : une image par frame décodée, dans l'ordre, sans
            // retiming — c'est justement la propriété que l'alignement
            // ci-dessus exige. Le mode par défaut de ffmpeg (cfr) peut dupliquer
            // ou sauter des images pour respecter un débit cible : faux ici.
            "-fps_mode", "passthrough",
            .. limit,
            "-q:v", quality.ToString(CultureInfo.InvariantCulture),
            "-start_number", startNumber,
            "-f", "image2",
            Path.Combine(outputDirectory, "%d.jpg"),
        ], ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Échec de l'extraction par lot (code {result.ExitCode}) :\n{result.StandardError}");
        }

        return Directory.EnumerateFiles(outputDirectory, "*.jpg").Count();
    }
}
