using System.Diagnostics;
using System.Globalization;

namespace DataMosher.Core.Tests;

/// <summary>
/// Fabrique de fixtures AVI/MPEG-4 via ffmpeg, générées à la volée pour les
/// tests — aucun binaire vidéo versionné dans le dépôt. Nécessite ffmpeg sur
/// le PATH : c'est ainsi que l'approche AVI/MPEG-4 elle-même (et la
/// convention d'offset idx1 qu'<see cref="AviIndex"/> applique) a été
/// validée empiriquement, pas supposée — voir le plan.
/// </summary>
internal static class AviFixtures
{
    /// <summary>
    /// Génère un AVI/MPEG-4 Part 2 (Xvid) synthétique. Avec les valeurs par
    /// défaut (20 frames, GOP de 5) : I-frames aux positions 0, 5, 10, 15,
    /// P-frames ailleurs — vérifié à la main pendant l'analyse qui a précédé
    /// cette implémentation.
    /// </summary>
    public static byte[] Generate(int frameCount = 20, int gopSize = 5, int width = 160, int height = 120, int fps = 10)
    {
        string path = Path.Combine(Path.GetTempPath(), $"datamosher-fixture-{Guid.NewGuid():N}.avi");
        double duration = frameCount / (double)fps;

        var psi = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("lavfi");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add($"testsrc=duration={duration.ToString(CultureInfo.InvariantCulture)}:size={width}x{height}:rate={fps}");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("mpeg4");
        psi.ArgumentList.Add("-vtag");
        psi.ArgumentList.Add("XVID");
        psi.ArgumentList.Add("-g");
        psi.ArgumentList.Add(gopSize.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-qscale:v");
        psi.ArgumentList.Add("5");
        psi.ArgumentList.Add(path);

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg n'a pas démarré.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException(
                "ffmpeg introuvable sur le PATH — requis pour générer les fixtures de ces tests " +
                "(voir le plan : l'approche AVI/MPEG-4 a elle-même été validée empiriquement via ffmpeg).", ex);
        }

        using (process)
        {
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                string stderr = process.StandardError.ReadToEnd();
                throw new InvalidOperationException($"ffmpeg a échoué (code {process.ExitCode}) :\n{stderr}");
            }
        }

        try
        {
            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
