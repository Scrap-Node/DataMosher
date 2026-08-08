using System.Diagnostics;
using System.Globalization;

namespace DataMosher.Core.Tests;

/// <summary>
/// Fabrique de fixtures AVI/MPEG-4 via ffmpeg, générées à la volée pour les
/// tests — aucun binaire vidéo versionné dans le dépôt. Nécessite ffmpeg sur
/// le PATH : c'est ainsi que l'approche AVI/MPEG-4 elle-même (et la
/// convention d'offset idx1 qu'<see cref="AviIndex"/> applique) a été
/// validée empiriquement, pas supposée — voir le plan. Fournit aussi le
/// test décisif du plan lui-même (<see cref="DecodeErrors"/>) : après
/// chaque opération de moshing, "ffmpeg -v error -f null -" doit sortir une
/// erreur vide.
/// </summary>
internal static class AviFixtures
{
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
    /// Décode le fichier avec "ffmpeg -v error -f null -" et renvoie sa
    /// sortie d'erreur — vide si et seulement si le décodage n'a signalé
    /// aucun problème. C'est exactement le test qui a validé l'approche
    /// pendant l'analyse initiale (suppression d'I-frame, duplication de
    /// P-frame : zéro erreur de décodage) ; ici, un test à part entière.
    /// </summary>
    public static string DecodeErrors(byte[] aviBytes)
    {
        string path = TempPath("avi");
        File.WriteAllBytes(path, aviBytes);
        try
        {
            using var process = StartFfmpeg(["-v", "error", "-i", path, "-f", "null", "-"]);
            process.WaitForExit();
            return process.StandardError.ReadToEnd();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] RunFfmpegToFile(string[] args, string extension)
    {
        string path = TempPath(extension);
        try
        {
            using var process = StartFfmpeg(["-y", "-hide_banner", "-loglevel", "error", .. args, path]);
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                string stderr = process.StandardError.ReadToEnd();
                throw new InvalidOperationException($"ffmpeg a échoué (code {process.ExitCode}) :\n{stderr}");
            }
            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Process StartFfmpeg(string[] args)
    {
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            return Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg n'a pas démarré.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException(
                "ffmpeg introuvable sur le PATH — requis pour ces tests " +
                "(voir le plan : l'approche AVI/MPEG-4 a elle-même été validée empiriquement via ffmpeg).", ex);
        }
    }

    private static string TempPath(string extension) =>
        Path.Combine(Path.GetTempPath(), $"datamosher-fixture-{Guid.NewGuid():N}.{extension}");

    private static string Inv(IFormattable value) => value.ToString(null, CultureInfo.InvariantCulture);
}
