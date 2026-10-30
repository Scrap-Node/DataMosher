using System.Globalization;

namespace DataMosher.Core;

/// <summary>
/// L'export partageable : l'AVI moshé, décodé par ffmpeg comme pour les
/// aperçus, puis réencodé en MP4. L'effet y est figé, tel que l'app le
/// montre : un lecteur n'a plus à décoder un flux aux références cassées, que
/// chacun interprète à sa façon, quand il ne refuse pas l'AVI tout court.
///
/// Jamais libx264, qui est GPL : l'encodeur H.264 de l'OS (VideoToolbox sur
/// macOS, Media Foundation sous Windows), et à défaut le MPEG-4 Part 2 natif
/// de ffmpeg, dans le même conteneur MP4. Le son n'existe pas : l'import le
/// retire déjà (voir <see cref="FfmpegImport"/>).
/// </summary>
public static class FfmpegExport
{
    /// <summary>Les encodeurs essayés, dans l'ordre, sur cette machine.</summary>
    public static IReadOnlyList<string> Mp4Encoders() =>
        OperatingSystem.IsMacOS() ? ["h264_videotoolbox", "mpeg4"]
        : OperatingSystem.IsWindows() ? ["h264_mf", "mpeg4"]
        : ["mpeg4"];

    /// <summary>
    /// Réencode <paramref name="inputPath"/> en MP4 dans <paramref name="outputPath"/>,
    /// avec le premier encodeur de <see cref="Mp4Encoders"/> qui marche. Le
    /// format est forcé : <paramref name="outputPath"/> peut être un temporaire sans extension parlante.
    /// </summary>
    /// <param name="runner">ffmpeg et ffprobe.</param>
    /// <param name="inputPath">L'AVI moshé.</param>
    /// <param name="outputPath">Le MP4 à écrire, remplacé s'il existe.</param>
    /// <param name="totalFrames">Nombre de frames de l'AVI, pour la progression.</param>
    /// <param name="fps">Débit d'images de l'AVI, pour le débit binaire.</param>
    /// <param name="progress">Avancement, de 0 à 1 ; repart de 0 si un encodeur échoue et que le suivant prend la main.</param>
    /// <param name="ct">Arrête ffmpeg.</param>
    /// <returns>L'encodeur qui a servi.</returns>
    public static Task<string> ToMp4Async(
        FfmpegRunner runner, string inputPath, string outputPath, int totalFrames, double fps,
        IProgress<double>? progress = null, CancellationToken ct = default) =>
        ToMp4Async(runner, inputPath, outputPath, totalFrames, fps, Mp4Encoders(), progress, ct);

    internal static async Task<string> ToMp4Async(
        FfmpegRunner runner, string inputPath, string outputPath, int totalFrames, double fps,
        IReadOnlyList<string> encoders, IProgress<double>? progress, CancellationToken ct)
    {
        var (width, height) = await ProbeSizeAsync(runner, inputPath, ct).ConfigureAwait(false);
        long bitrate = Bitrate(width, height, fps);

        var failures = new List<string>();
        foreach (string encoder in encoders)
        {
            progress?.Report(0);
            var result = await runner.RunFfmpegAsync(
                Arguments(encoder, inputPath, outputPath, bitrate),
                line =>
                {
                    if (totalFrames > 0 && ParseProgressFrame(line) is { } frame)
                        progress?.Report(Math.Min(1, (double)frame / totalFrames));
                },
                ct).ConfigureAwait(false);

            if (result.Success)
            {
                progress?.Report(1);
                return encoder;
            }
            failures.Add($"{encoder} (code {result.ExitCode}) : {LastLines(result.StandardError)}");
        }

        throw new InvalidOperationException("Aucun encodeur n'a pu produire le MP4.\n" + string.Join('\n', failures));
    }

    /// <summary>Les arguments de ffmpeg pour un encodeur donné.</summary>
    internal static List<string> Arguments(string encoder, string inputPath, string outputPath, long bitrate)
    {
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error", "-nostats",
            "-progress", "pipe:1",
            "-i", inputPath,
            "-map", "0:v:0", "-an",
            // une image par frame décodée, comme les aperçus (voir FfmpegFrames)
            "-fps_mode", "passthrough",
            // le 4:2:0 du H.264 exige des dimensions paires
            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
            "-pix_fmt", "yuv420p",
            "-c:v", encoder,
        };

        string rate = bitrate.ToString(CultureInfo.InvariantCulture);
        switch (encoder)
        {
            case "h264_videotoolbox":
                // repli logiciel d'Apple si la puce n'a pas d'encodeur matériel libre
                args.AddRange(["-b:v", rate, "-allow_sw", "1"]);
                break;
            case "mpeg4":
                // qualité fixe proche de la source : le débit d'un MPEG-4 Part 2 se règle mal
                args.AddRange(["-q:v", "2"]);
                break;
            default:
                args.AddRange(["-b:v", rate]);
                break;
        }

        // l'index en tête : la vidéo démarre avant d'être entièrement téléchargée
        args.AddRange(["-movflags", "+faststart", "-f", "mp4", outputPath]);
        return args;
    }

    /// <summary>
    /// Débit visé : 0,2 bit par pixel et par image, généreux pour du H.264,
    /// parce qu'une image moshée, pleine de blocs et de bavures, se compresse mal.
    /// </summary>
    internal static long Bitrate(int width, int height, double fps)
    {
        double rate = width * (double)height * (fps > 0 ? fps : 25) * 0.2;
        return (long)Math.Clamp(rate, 2_000_000, 60_000_000);
    }

    /// <summary>Le numéro de frame d'une ligne de <c>-progress</c> (<c>frame=42</c>), sinon null.</summary>
    internal static int? ParseProgressFrame(string line) =>
        line.StartsWith("frame=", StringComparison.Ordinal)
        && int.TryParse(line.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out int frame)
            ? frame
            : null;

    private static async Task<(int Width, int Height)> ProbeSizeAsync(FfmpegRunner runner, string path, CancellationToken ct)
    {
        var result = await runner.RunFfprobeAsync(
        [
            "-v", "error", "-select_streams", "v:0",
            "-show_entries", "stream=width,height", "-of", "csv=s=x:p=0",
            path,
        ], ct).ConfigureAwait(false);

        var parts = result.StandardOutput.Trim().Split('x');
        if (!result.Success || parts.Length != 2
            || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out int width)
            || !int.TryParse(parts[1], CultureInfo.InvariantCulture, out int height))
        {
            throw new InvalidOperationException($"Taille de la vidéo illisible :\n{result.StandardError}");
        }
        return (width, height);
    }

    private static string LastLines(string text, int count = 3) =>
        string.Join(" | ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(count));
}
