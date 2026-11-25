using System.Globalization;

namespace DataMosher.Core;

/// <summary>Réglages d'import/transcodage. Le GOP est le seul réglage que le
/// plan expose côté UI : "GOP court = plus d'I-frames = plus de matière à
/// moshér".</summary>
public sealed record ImportOptions
{
    public int GopSize { get; init; } = 12;

    /// <summary><c>-qscale:v</c> : 1 (meilleure qualité) .. 31 (pire).</summary>
    public int Quality { get; init; } = 5;
}

/// <summary>
/// Transcode une source quelconque en AVI/MPEG-4 Part 2 (Xvid) — workflow
/// "à l'Avidemux" du plan : n'importe quelle source en entrée, un seul
/// format à parser/écrire ensuite (<see cref="AviIndex"/>/<see cref="AviWriter"/>).
/// </summary>
public static class FfmpegImport
{
    public static async Task ImportAsync(
        FfmpegRunner runner, string sourcePath, string outputPath, ImportOptions options, CancellationToken ct = default)
    {
        var result = await runner.RunFfmpegAsync(
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", sourcePath,
            "-c:v", "mpeg4", "-vtag", "XVID",
            "-g", options.GopSize.ToString(CultureInfo.InvariantCulture),
            "-qscale:v", options.Quality.ToString(CultureInfo.InvariantCulture),
            // Sans piste audio : AviWriter refuse de toute façon les fichiers
            // avec audio (désynchronisation à l'édition, voir AviWriter) —
            // inutile de la transcoder pour la jeter à la première édition.
            // Ça règle aussi le problème à la racine pour le flux normal
            // (import → édition → export) : un fichier fraîchement importé
            // n'a jamais d'audio, donc jamais ce refus.
            "-an",
            // La vidéo commence à 0, même quand la source la fait démarrer
            // après l'audio, ou qu'un AVI à B-frames décale sa première
            // frame : la cadence constante, ci-dessous, comblerait sinon ce
            // début par des copies de la première frame (15 pour une vidéo
            // qui démarre 0,5 s après l'audio, à 30 im/s).
            "-vf", "setpts=PTS-STARTPTS",
            // Une frame par chunk, à cadence constante. Sans ça, une source à
            // cadence variable (téléphone, capture d'écran), ou un AVI à
            // B-frames dont les timestamps ont des trous, laisse ffmpeg
            // combler chaque trou par un chunk vide, qu'AviIndex refuse : pas
            // d'en-tête VOP. Ici, le trou devient une vraie frame, répétée.
            // Une source déjà à cadence constante, qui commence à 0, donne le
            // même fichier, octet pour octet.
            "-fps_mode", "cfr",
            outputPath,
        ], ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Échec du transcodage import (code {result.ExitCode}) :\n{result.StandardError}");
        }
    }
}
