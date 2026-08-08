using System.Globalization;

namespace DataMosher.Core;

/// <summary>
/// Extraction d'une frame unique en JPEG — sert aussi bien aux vignettes de
/// timeline (à l'import, une par frame ou par intervalle) qu'à l'aperçu à la
/// tête de lecture (une par déplacement), la mise en cache étant la
/// responsabilité de l'appelant (voir <see cref="FrameCache"/>).
/// </summary>
public static class FfmpegThumbnails
{
    /// <summary>
    /// Extrait la frame à l'instant <paramref name="timestamp"/> (secondes)
    /// de <paramref name="sourcePath"/>, écrite en JPEG à <paramref
    /// name="outputJpegPath"/>. "-ss" AVANT "-i" : seek rapide par
    /// conteneur (saute aux keyframes), pas un seek précis à la frame près
    /// — largement suffisant pour une vignette, et bien plus rapide qu'un
    /// décodage depuis le début à chaque appel.
    /// </summary>
    public static async Task ExtractFrameAsync(
        FfmpegRunner runner, string sourcePath, double timestamp, string outputJpegPath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputJpegPath) is { Length: > 0 } dir ? dir : ".");

        var result = await runner.RunFfmpegAsync(
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-ss", timestamp.ToString(CultureInfo.InvariantCulture),
            "-i", sourcePath,
            "-frames:v", "1", "-q:v", "3",
            // Forcé plutôt que deviné depuis l'extension : les chemins de
            // FrameCache n'en portent aucune (générique, pas censé savoir
            // que c'est un JPEG) — sans "-f", ffmpeg refuse "faute de savoir
            // choisir un format de sortie".
            "-f", "image2",
            outputJpegPath,
        ], ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Échec de l'extraction de vignette (code {result.ExitCode}) :\n{result.StandardError}");
        }
    }

    /// <summary>
    /// Extrait la frame à l'INDICE DÉCODÉ <paramref name="frameIndex"/>
    /// (0-based) de <paramref name="sourcePath"/> — précis à la frame près,
    /// contrairement à <see cref="ExtractFrameAsync"/> qui saute aux
    /// keyframes. Décode depuis le début à chaque appel (pas de "-ss") :
    /// plus lent sur un long flux, mais correct par construction, et c'est
    /// justement la précision qui compte pour l'aperçu avant/après d'un
    /// fichier moshé — se tromper de frame y montrerait la mauvaise bavure.
    /// </summary>
    public static async Task ExtractFrameByIndexAsync(
        FfmpegRunner runner, string sourcePath, int frameIndex, string outputJpegPath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputJpegPath) is { Length: > 0 } dir ? dir : ".");

        var result = await runner.RunFfmpegAsync(
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", sourcePath,
            "-vf", $"select='eq(n\\,{frameIndex.ToString(CultureInfo.InvariantCulture)})'",
            "-vsync", "0", "-frames:v", "1", "-q:v", "3",
            "-f", "image2", // voir la même note dans ExtractFrameAsync
            outputJpegPath,
        ], ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Échec de l'extraction de vignette par indice (code {result.ExitCode}) :\n{result.StandardError}");
        }
    }
}
