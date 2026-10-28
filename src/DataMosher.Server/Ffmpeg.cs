using DataMosher.Core;

namespace DataMosher.Server;

/// <summary>
/// ffmpeg et ffprobe, cherchés une fois : embarqués à côté de l'application
/// (<c>ffmpeg-bin/</c>), sinon sur le PATH. Introuvables, l'import le dit au lieu
/// d'empêcher l'application de démarrer.
/// </summary>
public sealed class Ffmpeg
{
    private readonly Lazy<FfmpegRunner> _runner = new(() => FfmpegRunner.Resolve(AppContext.BaseDirectory));

    /// <exception cref="FileNotFoundException">ffmpeg ou ffprobe introuvables.</exception>
    public FfmpegRunner Runner => _runner.Value;
}
