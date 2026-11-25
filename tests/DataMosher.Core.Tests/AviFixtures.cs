using System.Globalization;
using System.Text.RegularExpressions;

namespace DataMosher.Core.Tests;

/// <summary>
/// Fabrique de fixtures AVI/MPEG-4 via ffmpeg, générées à la volée pour les
/// tests — aucun binaire vidéo versionné dans le dépôt. Passe par
/// <see cref="FfmpegRunner"/> (résolution + lecture parallèle de stdout/
/// stderr) plutôt que d'invoquer ffmpeg à la main : un fichier
/// volontairement bendé produit des milliers de lignes d'erreur sur stderr,
/// et un <c>WaitForExit()</c> lancé avant d'avoir drainé ce flux bloque
/// indéfiniment dès que le tampon du tube (~64 Ko) se remplit — un vrai
/// deadlock qui a existé ici sans jamais se déclencher tant que stderr
/// restait vide sur des fichiers sains.
/// </summary>
internal static class AviFixtures
{
    // "Path.GetTempPath()" comme dossier d'app : on sait qu'il n'y a jamais
    // de "ffmpeg-bin/" à sa racine, donc Resolve retombe systématiquement
    // sur le PATH (le ffmpeg du système) — c'est exactement ce que ces
    // fixtures veulent, ffmpeg embarqué ou non.
    private static readonly FfmpegRunner Runner = FfmpegRunner.Resolve(Path.GetTempPath());

    /// <summary>
    /// Génère un AVI/MPEG-4 Part 2 (Xvid) synthétique, vidéo seule. Avec les
    /// valeurs par défaut (20 frames, GOP de 5) : I-frames aux positions
    /// 0, 5, 10, 15, P-frames ailleurs — vérifié à la main pendant l'analyse
    /// qui a précédé cette implémentation.
    /// </summary>
    public static byte[] Generate(int frameCount = 20, int gopSize = 5, int width = 160, int height = 120, int fps = 10)
    {
        double duration = frameCount / (double)fps;
        string[] args =
        [
            "-f", "lavfi", "-i", $"testsrc=duration={Inv(duration)}:size={width}x{height}:rate={fps}",
            "-c:v", "mpeg4", "-vtag", "XVID", "-g", Inv(gopSize), "-qscale:v", "5",
        ];
        return RunFfmpegToFile(args, extension: "avi");
    }

    /// <summary>
    /// Comme <see cref="Generate"/>, à une cadence donnée en fraction, comme
    /// ffmpeg l'écrit (<c>30000/1001</c> : 29,97 im/s) : le "strh" porte alors
    /// 1001/30000, et "avih" une durée de frame arrondie à la microseconde.
    /// </summary>
    public static byte[] GenerateAtRate(int frameCount, int gopSize, string rate, int width = 32, int height = 32)
    {
        string[] args =
        [
            "-f", "lavfi", "-i", $"testsrc=size={width}x{height}:rate={rate}", "-frames:v", Inv(frameCount),
            "-c:v", "mpeg4", "-vtag", "XVID", "-g", Inv(gopSize), "-qscale:v", "5",
        ];
        return RunFfmpegToFile(args, extension: "avi");
    }

    /// <summary>Comme <see cref="Generate"/>, mais avec une piste audio
    /// (sinus, PCM) en plus — pour exercer le rejet des fichiers avec audio
    /// côté <see cref="AviWriter"/>.</summary>
    public static byte[] GenerateWithAudio(int frameCount = 20, int gopSize = 5, int width = 160, int height = 120, int fps = 10)
    {
        double duration = frameCount / (double)fps;
        string[] args =
        [
            "-f", "lavfi", "-i", $"testsrc=duration={Inv(duration)}:size={width}x{height}:rate={fps}",
            "-f", "lavfi", "-i", $"sine=frequency=440:duration={Inv(duration)}",
            "-c:v", "mpeg4", "-vtag", "XVID", "-g", Inv(gopSize), "-qscale:v", "5", "-c:a", "pcm_s16le",
        ];
        return RunFfmpegToFile(args, extension: "avi");
    }

    /// <summary>Une source "quelconque" pour tester l'import — MP4/mpeg4
    /// natif, délibérément PAS un AVI, pour prouver que
    /// <see cref="FfmpegImport"/> accepte bien autre chose que le format
    /// cible (le workflow "à l'Avidemux" du plan). Encodeur natif mpeg4,
    /// jamais libx264 : cohérent avec le reste du dépôt qui n'a besoin
    /// d'aucun codec GPL, même côté outillage de test.</summary>
    public static byte[] GenerateMp4Source(int frameCount = 20, int width = 160, int height = 120, int fps = 10)
    {
        double duration = frameCount / (double)fps;
        string[] args =
        [
            "-f", "lavfi", "-i", $"testsrc=duration={Inv(duration)}:size={width}x{height}:rate={fps}",
            "-c:v", "mpeg4",
        ];
        return RunFfmpegToFile(args, extension: "mp4");
    }

    /// <summary>
    /// Une source à cadence variable, comme une vidéo de téléphone : une frame
    /// sur sept manque, et les timestamps gardent les trous
    /// (<c>-fps_mode vfr</c>). 10 im/s nominales, <paramref name="seconds"/>
    /// secondes.
    /// </summary>
    public static byte[] GenerateVfrMp4Source(int seconds = 3)
    {
        string[] args =
        [
            "-f", "lavfi", "-i", $"testsrc=duration={Inv(seconds)}:size=160x120:rate=10",
            "-vf", "select='not(eq(mod(n\\,7)\\,3))'", "-fps_mode", "vfr",
            "-c:v", "mpeg4",
        ];
        return RunFfmpegToFile(args, extension: "mp4");
    }

    /// <summary>
    /// Une vidéo qui démarre <paramref name="delay"/> s après son audio, comme
    /// souvent à la sortie d'un téléphone ou d'un montage : 10 im/s,
    /// <paramref name="seconds"/> secondes de vidéo. MPEG-4 et AAC natifs.
    /// </summary>
    public static byte[] GenerateMp4WithLateVideo(int seconds = 3, double delay = 0.5)
    {
        string[] args =
        [
            "-f", "lavfi", "-i", $"sine=duration={Inv(seconds + delay)}",
            "-itsoffset", Inv(delay), "-f", "lavfi", "-i", $"testsrc=duration={Inv(seconds)}:size=160x120:rate=10",
            "-map", "1:v", "-map", "0:a", "-c:v", "mpeg4", "-c:a", "aac",
        ];
        return RunFfmpegToFile(args, extension: "mp4");
    }

    /// <summary>
    /// Un AVI à B-frames. L'AVI ne porte pas de timestamps de présentation :
    /// ffmpeg en déduit qui ont des trous, comme ceux d'une source à cadence
    /// variable. MPEG-4 natif, jamais libx264 (voir <see cref="GenerateMp4Source"/>) :
    /// un AVI H.264 à B-frames a les mêmes trous.
    /// </summary>
    public static byte[] GenerateAviWithBFrames(int frameCount = 20, int fps = 10)
    {
        double duration = frameCount / (double)fps;
        string[] args =
        [
            "-f", "lavfi", "-i", $"testsrc=duration={Inv(duration)}:size=160x120:rate={fps}",
            "-c:v", "mpeg4", "-bf", "2",
        ];
        return RunFfmpegToFile(args, extension: "avi");
    }

    /// <summary>Sortie d'erreur de <see cref="Decode"/> — vide si et
    /// seulement si le décodage n'a rien signalé. Bon oracle pour un fichier
    /// SAIN (c'est exactement ce qui a validé l'approche pendant l'analyse
    /// initiale : suppression d'I-frame, duplication de P-frame, zéro
    /// erreur). MAUVAIS oracle pour un fichier volontairement bendé, où
    /// produire des erreurs macrobloc est l'effet recherché — utiliser
    /// <see cref="Decode"/> directement dans ce cas.</summary>
    public static string DecodeErrors(byte[] aviBytes) => Decode(aviBytes).Stderr;

    /// <summary>
    /// Décode le fichier et rend compte du résultat : code de sortie, texte
    /// d'erreur brut, nombre de lignes d'erreur, et nombre de frames
    /// réellement décodées (<c>ffprobe -count_frames</c>, qui décode pour de
    /// vrai plutôt que de lire une métadonnée déclarative — celle-ci peut
    /// être fausse sur un fichier reconstruit à la main).
    /// </summary>
    public static DecodeReport Decode(byte[] aviBytes)
    {
        string path = TempPath("avi");
        File.WriteAllBytes(path, aviBytes);
        try
        {
            var decoded = Runner.RunFfmpegAsync(["-v", "error", "-i", path, "-f", "null", "-"])
                .GetAwaiter().GetResult();
            int errorLines = decoded.StandardError.Length == 0
                ? 0
                : decoded.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

            var probed = Runner.RunFfprobeAsync(
            [
                "-v", "error", "-count_frames", "-select_streams", "v:0",
                "-show_entries", "stream=nb_read_frames",
                "-of", "default=noprint_wrappers=1:nokey=1",
                path,
            ]).GetAwaiter().GetResult();
            int decodedFrames = int.TryParse(probed.StandardOutput.Trim(), out int n) ? n : -1;

            return new DecodeReport(decoded.ExitCode, decoded.StandardError, errorLines, decodedFrames);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Comme <see cref="Generate"/>, à une cadence quelconque (« 30000/1001 »,
    /// « 25 »…) et avec les réglages par défaut de <see cref="FfmpegImport"/>
    /// (GOP de 12, qualité 5) : ce que donnerait l'import d'une source à cette
    /// cadence. <paramref name="extra"/> s'ajoute aux options de l'encodeur.
    /// </summary>
    public static byte[] GenerateAtRate(string rate, int frameCount, int gopSize = 12, params string[] extra)
    {
        string[] args =
        [
            "-f", "lavfi", "-i", $"testsrc=size=160x120:rate={rate}",
            "-frames:v", Inv(frameCount),
            "-c:v", "mpeg4", "-vtag", "XVID", "-g", Inv(gopSize), "-qscale:v", "5",
            .. extra,
        ];
        return RunFfmpegToFile(args, extension: "avi");
    }

    /// <summary>
    /// Ce que le décodeur mpeg4 de ffmpeg lit dans l'en-tête des
    /// <paramref name="frameCount"/> VOP du flux (<c>-debug pict</c>), dans
    /// l'ordre : type, vop_quant, vop_fcode_forward et vop_time_increment.
    /// ffmpeg décode d'abord le début du fichier pour le sonder : seules
    /// comptent les <paramref name="frameCount"/> dernières lignes. Elles sont
    /// cherchées sans leur préfixe « [mpeg4 @ …] », qu'av_log omet quand la
    /// ligne d'avant ne finit pas par un saut de ligne, comme celle de la
    /// progression (retirée par <c>-nostats</c>) sur une machine lente.
    /// </summary>
    public static IReadOnlyList<(char Type, int Quant, int FCode, int TimeIncrement)> DecoderVopHeaders(byte[] aviBytes, int frameCount)
    {
        string path = TempPath("avi");
        File.WriteAllBytes(path, aviBytes);
        try
        {
            var result = Runner.RunFfmpegAsync(
                ["-hide_banner", "-nostats", "-loglevel", "debug", "-threads", "1", "-debug", "pict", "-i", path, "-f", "null", "-"])
                .GetAwaiter().GetResult();
            var lines = Regex.Matches(result.StandardError, @"qp:(\d+) fc:(\d+),\d+ ([IPBS]) .*? tincr:(-?\d+)")
                .Select(m => (m.Groups[3].Value[0], Int(m.Groups[1].Value), Int(m.Groups[2].Value), Int(m.Groups[4].Value)))
                .ToList();
            if (lines.Count < frameCount)
            {
                string mpeg4 = string.Join('\n', result.StandardError.Split('\n').Where(l => l.Contains("mpeg4") || l.Contains("qp:")));
                throw new InvalidOperationException(
                    $"ffmpeg n'a décrit que {lines.Count} en-têtes VOP sur {frameCount} :\n{mpeg4[^Math.Min(mpeg4.Length, 6000)..]}");
            }
            return lines.TakeLast(frameCount).ToList();
        }
        finally
        {
            File.Delete(path);
        }

        static int Int(string s) => int.Parse(s, CultureInfo.InvariantCulture);
    }

    private static byte[] RunFfmpegToFile(string[] args, string extension)
    {
        string path = TempPath(extension);
        try
        {
            var result = Runner.RunFfmpegAsync(["-y", "-hide_banner", "-loglevel", "error", .. args, path])
                .GetAwaiter().GetResult();
            if (!result.Success)
            {
                throw new InvalidOperationException(
                    $"ffmpeg a échoué (code {result.ExitCode}) :\n{result.StandardError}");
            }
            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string TempPath(string extension) =>
        Path.Combine(Path.GetTempPath(), $"datamosher-fixture-{Guid.NewGuid():N}.{extension}");

    private static string Inv(IFormattable value) => value.ToString(null, CultureInfo.InvariantCulture);
}

/// <summary>Résultat d'un décodage complet via <see cref="AviFixtures.Decode"/>.</summary>
internal sealed record DecodeReport(int ExitCode, string Stderr, int ErrorLines, int DecodedFrames)
{
    /// <summary>Vrai si et seulement si le décodage n'a rien signalé —
    /// l'oracle attendu pour un fichier SAIN, jamais pour un fichier bendé.</summary>
    public bool Clean => ExitCode == 0 && Stderr.Length == 0;
}
