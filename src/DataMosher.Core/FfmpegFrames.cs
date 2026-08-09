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
/// <see cref="AviWriter.MapToOutputFrameNumbers"/> plutôt qu'avec une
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
    /// <see cref="AviWriter.MapToOutputFrameNumbers"/> — pas de padding,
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
    public static async Task<int> ExtractAllAsync(
        FfmpegRunner runner, string sourcePath, string outputDirectory,
        int scaleWidth = DefaultScaleWidth, int quality = 7,
        int? rangeStart = null, int? rangeEndExclusive = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);

        string scaleFilter = $"scale='min({scaleWidth.ToString(CultureInfo.InvariantCulture)},iw)':-2";
        string startNumber = "0";
        string videoFilter = scaleFilter;

        if (rangeStart is { } start && rangeEndExclusive is { } endExclusive)
        {
            if (endExclusive <= start)
                throw new ArgumentOutOfRangeException(nameof(rangeEndExclusive), "La fenêtre doit être non vide.");
            // La virgule dans "between(n,a,b)" doit être échappée pour ne pas
            // être lue comme un séparateur ENTRE deux filtres du graphe.
            videoFilter = $"select='between(n\\,{start.ToString(CultureInfo.InvariantCulture)}\\,{(endExclusive - 1).ToString(CultureInfo.InvariantCulture)})',{scaleFilter}";
            startNumber = start.ToString(CultureInfo.InvariantCulture);
        }
        else if (rangeStart is not null || rangeEndExclusive is not null)
        {
            throw new ArgumentException("rangeStart et rangeEndExclusive doivent être fournis ensemble, ou omis ensemble.");
        }

        var result = await runner.RunFfmpegAsync(
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", sourcePath,
            "-vf", videoFilter,
            // passthrough : une image par frame décodée, dans l'ordre, sans
            // retiming — c'est justement la propriété que l'alignement
            // ci-dessus exige. Le mode par défaut de ffmpeg (cfr) peut dupliquer
            // ou sauter des images pour respecter un débit cible : faux ici.
            "-fps_mode", "passthrough",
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
