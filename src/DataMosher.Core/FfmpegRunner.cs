using System.Diagnostics;

namespace DataMosher.Core;

/// <summary>Résultat d'une invocation ffmpeg/ffprobe.</summary>
public sealed record FfmpegResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Success => ExitCode == 0;
}

/// <summary>
/// Encapsule TOUT accès au binaire ffmpeg/ffprobe — le seul point du code
/// qui sait comment le trouver et l'invoquer (voir le plan : "à encapsuler
/// dans un seul FfmpegRunner pour rester remplaçable"). Premier ajout de
/// dépendance externe à l'exécution : process séparé, jamais lié — voir
/// tools/ffmpeg/ pour la provenance et la licence (LGPL uniquement) des
/// binaires embarqués.
/// </summary>
public sealed class FfmpegRunner
{
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegRunner(string ffmpegPath, string ffprobePath)
    {
        _ffmpegPath = ffmpegPath;
        _ffprobePath = ffprobePath;
    }

    /// <summary>
    /// Résout les binaires, dans l'ordre :
    /// 1. Une copie embarquée sous "ffmpeg-bin/" à côté de l'exécutable de
    ///    l'app (scénario publié — voir tools/ffmpeg/ et le câblage csproj
    ///    qui l'y copie au moment du build/publish).
    /// 2. Le PATH (scénario dev : le ffmpeg du système, comme les tests de
    ///    ce dépôt qui l'utilisent déjà pour générer leurs fixtures).
    /// </summary>
    /// <param name="appBaseDirectory">Dossier de l'exécutable de l'app
    /// (typiquement <c>AppContext.BaseDirectory</c> côté appelant) — pas
    /// codé en dur ici pour rester testable indépendamment du process de
    /// test lui-même.</param>
    /// <exception cref="FileNotFoundException">Ni copie embarquée, ni PATH
    /// — échec explicite plutôt qu'un comportement silencieusement dégradé.</exception>
    public static FfmpegRunner Resolve(string appBaseDirectory) =>
        Resolve(appBaseDirectory, Environment.GetEnvironmentVariable("PATH"));

    /// <summary>
    /// Comme <see cref="Resolve(string)"/>, mais cherche dans le PATH donné
    /// plutôt que dans celui du processus. Un test peut ainsi vider le PATH
    /// sans modifier l'environnement, que lisent en même temps les tests qui
    /// tournent en parallèle.
    /// </summary>
    internal static FfmpegRunner Resolve(string appBaseDirectory, string? pathVariable)
    {
        string exeSuffix = OperatingSystem.IsWindows() ? ".exe" : "";
        string embeddedDir = Path.Combine(appBaseDirectory, "ffmpeg-bin");
        string embeddedFfmpeg = Path.Combine(embeddedDir, "ffmpeg" + exeSuffix);
        string embeddedFfprobe = Path.Combine(embeddedDir, "ffprobe" + exeSuffix);

        if (File.Exists(embeddedFfmpeg) && File.Exists(embeddedFfprobe))
            return new FfmpegRunner(embeddedFfmpeg, embeddedFfprobe);

        string ffmpegName = "ffmpeg" + exeSuffix;
        string ffprobeName = "ffprobe" + exeSuffix;
        string? pathFfmpeg = FindOnPath(ffmpegName, pathVariable);
        string? pathFfprobe = FindOnPath(ffprobeName, pathVariable);
        if (pathFfmpeg is not null && pathFfprobe is not null)
            return new FfmpegRunner(pathFfmpeg, pathFfprobe);

        throw new FileNotFoundException(
            $"ffmpeg/ffprobe introuvables : ni embarqués dans \"{embeddedDir}\", ni sur le PATH.");
    }

    private static string? FindOnPath(string fileName, string? pathVar)
    {
        if (string.IsNullOrEmpty(pathVar)) return null;
        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            if (dir.Length == 0) continue;
            string candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public Task<FfmpegResult> RunFfmpegAsync(IEnumerable<string> args, CancellationToken ct = default) =>
        RunAsync(_ffmpegPath, args, null, Started, ct);

    /// <summary>
    /// ffmpeg, en lisant sa sortie standard ligne à ligne pendant qu'il
    /// tourne : c'est là que <c>-progress pipe:1</c> écrit son avancement. La
    /// sortie standard n'est alors pas gardée dans le résultat.
    /// </summary>
    public Task<FfmpegResult> RunFfmpegAsync(IEnumerable<string> args, Action<string> onOutputLine, CancellationToken ct = default) =>
        RunAsync(_ffmpegPath, args, onOutputLine, Started, ct);

    public Task<FfmpegResult> RunFfprobeAsync(IEnumerable<string> args, CancellationToken ct = default) =>
        RunAsync(_ffprobePath, args, null, Started, ct);

    private static async Task<FfmpegResult> RunAsync(
        string exePath, IEnumerable<string> args, Action<string>? onOutputLine, Action<int>? started, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"\"{exePath}\" n'a pas démarré.");
        started?.Invoke(process.Id);

        // Les deux flux sont lus en parallèle AVANT d'attendre la fin du
        // process : les lire l'un après l'autre risquerait un blocage si
        // l'un des deux tampons se remplit pendant qu'on ignore l'autre.
        var stdoutTask = onOutputLine is null
            ? process.StandardOutput.ReadToEndAsync(ct)
            : ReadLinesAsync(process.StandardOutput, onOutputLine, ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cesser de l'attendre ne l'arrête pas : sans ça, un export
            // annulé continuerait d'encoder en arrière-plan.
            Kill(process);
            // Puis attendre qu'il soit parti : jusque-là, il tient ses fichiers
            // ouverts, et sous Windows l'appelant ne pourrait pas supprimer le
            // dossier qu'il quitte. Borné : un processus qui ne meurt pas ne
            // retient pas l'annulation.
            await WaitForExitAfterKillAsync(process).ConfigureAwait(false);
            throw;
        }
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);

        return new FfmpegResult(process.ExitCode, stdout, stderr);
    }

    private static async Task<string> ReadLinesAsync(StreamReader reader, Action<string> onLine, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line) onLine(line);
        return "";
    }

    /// <summary>Après <see cref="Kill"/> : sa sortie, 5 s au plus.</summary>
    private static async Task WaitForExitAfterKillAsync(Process process)
    {
        using var limit = new CancellationTokenSource(KillWait);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // toujours là au bout du délai : on rend la main quand même
        }
    }

    /// <summary>Le temps laissé à un processus tué pour sortir.</summary>
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Pour les tests : appelée avec le numéro de chaque processus lancé, dès
    /// son lancement. De quoi annuler pendant qu'il tourne, et vérifier qu'il
    /// est parti quand l'annulation rend la main.
    /// </summary>
    internal Action<int>? Started { get; set; }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // déjà terminé
        }
    }
}
