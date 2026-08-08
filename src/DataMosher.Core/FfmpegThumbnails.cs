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
            outputJpegPath,
        ], ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Échec de l'extraction de vignette (code {result.ExitCode}) :\n{result.StandardError}");
        }
    }
}
