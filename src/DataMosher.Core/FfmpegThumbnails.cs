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
    public static Task ExtractFrameByIndexAsync(
        FfmpegRunner runner, string sourcePath, int frameIndex, string outputJpegPath, CancellationToken ct = default) =>
        ExtractAsync(runner, [], sourcePath, frameIndex, frameIndex, outputJpegPath, startNumber: null, ct);

    /// <summary>
    /// La même image que <see cref="ExtractFrameByIndexAsync"/>, octet pour
    /// octet, mais décodée depuis l'I-frame <paramref name="keyframeIndex"/> qui
    /// la précède au lieu du début du fichier : le coût ne dépend plus de la
    /// place de la frame dans la vidéo. ffmpeg se positionne sur l'I-frame par
    /// l'index de l'AVI, au quart de frame près (une demi-frame tomberait, par
    /// arrondi, sur l'I-frame suivante quand deux se suivent), puis compte les
    /// frames à partir d'elle, par le même filtre <c>select</c> : sans lui, le
    /// JPEG change.
    ///
    /// À réserver à un fichier sain, comme la source importée : l'AVI moshé n'a
    /// pas de B-frames non plus, mais ffmpeg y masque les dégâts d'une I-frame
    /// détruite avec l'image d'avant, qu'on n'aurait pas décodée.
    /// </summary>
    /// <param name="keyframeIndex">Une I-frame, au plus <paramref name="frameIndex"/> ; 0 décode depuis le début.</param>
    /// <param name="timeBase">La base de temps du flux (son "strh"), qui doit commencer à 0.</param>
    public static Task ExtractFrameFromKeyframeAsync(
        FfmpegRunner runner, string sourcePath, int frameIndex, int keyframeIndex, AviTimeBase timeBase, string outputJpegPath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(timeBase);
        ArgumentOutOfRangeException.ThrowIfNegative(keyframeIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keyframeIndex, frameIndex);
        if (!timeBase.CanSeek) throw new ArgumentException("Le flux ne commence pas à 0 : impossible de s'y positionner.", nameof(timeBase));
        if (keyframeIndex == 0) return ExtractFrameByIndexAsync(runner, sourcePath, frameIndex, outputJpegPath, ct);

        return ExtractAsync(runner, SeekTo(keyframeIndex, timeBase), sourcePath, frameIndex - keyframeIndex, frameIndex - keyframeIndex,
            outputJpegPath, startNumber: null, ct);
    }

    /// <summary>
    /// Les frames d'indices décodés <c>[first, first + count)</c>, en un seul
    /// décodage, écrites dans <paramref name="outputDirectory"/> sous
    /// <c>{indice}.jpg</c> : les mêmes octets que <see cref="ExtractFrameByIndexAsync"/>
    /// pour chacune. Décoder jusqu'à la première coûte bien plus que les
    /// suivantes : l'aperçu moshé les prend d'avance, pour les pas ←/→.
    /// </summary>
    /// <returns>Le nombre d'images écrites, moins que <paramref name="count"/> au-delà de la fin.</returns>
    public static async Task<int> ExtractFramesByIndexAsync(
        FfmpegRunner runner, string sourcePath, int first, int count, string outputDirectory, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        Directory.CreateDirectory(outputDirectory);
        await ExtractAsync(runner, [], sourcePath, first, first + count - 1, Path.Combine(outputDirectory, "%d.jpg"), startNumber: first, ct)
            .ConfigureAwait(false);
        int written = 0;
        for (int i = first; i < first + count; i++)
            if (File.Exists(Path.Combine(outputDirectory, $"{i.ToString(CultureInfo.InvariantCulture)}.jpg"))) written++;
        return written;
    }

    /// <summary>Se positionner sur une I-frame : par l'index de l'AVI, sans décoder ce qui précède.</summary>
    private static string[] SeekTo(int keyframeIndex, AviTimeBase timeBase) =>
        ["-noaccurate_seek", "-ss", timeBase.SecondsAt(keyframeIndex + 0.25).ToString("0.000000", CultureInfo.InvariantCulture)];

    /// <summary>
    /// Les frames <c>[first, last]</c>, comptées depuis le point de départ du
    /// décodage. Le graphe de filtres est le même pour une frame et pour un
    /// lot : de lui dépendent les octets du JPEG.
    /// </summary>
    private static async Task ExtractAsync(
        FfmpegRunner runner, string[] seek, string sourcePath, int first, int last, string output, int? startNumber, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output) is { Length: > 0 } dir ? dir : ".");
        string a = first.ToString(CultureInfo.InvariantCulture);
        string b = last.ToString(CultureInfo.InvariantCulture);
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        args.AddRange(seek);
        args.AddRange(["-i", sourcePath]);
        args.AddRange(["-vf", first == last ? $"select='eq(n\\,{a})'" : $"select='between(n\\,{a}\\,{b})'"]);
        args.AddRange(["-vsync", "0", "-frames:v", (last - first + 1).ToString(CultureInfo.InvariantCulture), "-q:v", "3"]);
        if (startNumber is { } n) args.AddRange(["-start_number", n.ToString(CultureInfo.InvariantCulture)]);
        // voir la même note dans ExtractFrameAsync
        args.AddRange(["-f", "image2", output]);

        var result = await runner.RunFfmpegAsync(args, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Échec de l'extraction de vignette par indice (code {result.ExitCode}) :\n{result.StandardError}");
        }
    }
}
