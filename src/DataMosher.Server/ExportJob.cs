namespace DataMosher.Server;

/// <summary>Ce que produit l'export.</summary>
public enum ExportFormat
{
    /// <summary>Partageable : l'effet figé, réencodé en H.264 (MPEG-4 à défaut).</summary>
    Mp4,

    /// <summary>L'AVI moshé tel quel, pour continuer à le travailler ailleurs.</summary>
    Avi,
}

public enum ExportState
{
    Running,
    Done,
    Failed,
    Cancelled,
}

/// <summary>
/// Un export, suivi par le front jusqu'au bout : sa progression, son
/// annulation, et où il s'écrit. Dans l'application native, à l'endroit choisi
/// par « Enregistrer sous » ; sinon dans son dossier de travail, d'où le
/// navigateur le télécharge. Son état change depuis la tâche qui encode et se
/// lit depuis les requêtes : il passe par un verrou.
/// </summary>
public sealed class ExportJob : IProgress<double>
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly string? _savePath;
    private ExportState _state = ExportState.Running;
    private double _progress;
    private string? _encoder;
    private string? _error;

    public ExportJob(ExportFormat format, string fileName, string directory, string? savePath)
    {
        Id = Guid.NewGuid().ToString("N")[..12];
        Format = format;
        FileName = savePath is null ? fileName : Path.GetFileName(savePath);
        Directory = directory;
        _savePath = savePath;
        OutputPath = savePath ?? Path.Combine(directory, fileName);
    }

    public string Id { get; }
    public ExportFormat Format { get; }
    public string FileName { get; }

    /// <summary>Dossier de travail de l'export, supprimé avec lui.</summary>
    public string Directory { get; }

    /// <summary>Le fichier final : choisi par l'utilisateur, ou à télécharger.</summary>
    public string OutputPath { get; }

    /// <summary>Écrit là où l'utilisateur l'a choisi : rien à télécharger.</summary>
    public bool Saved => _savePath is not null;

    public CancellationToken Token => _cts.Token;

    public ExportState State
    {
        get
        {
            lock (_lock) return _state;
        }
    }

    public void Report(double value)
    {
        lock (_lock)
        {
            if (_state == ExportState.Running) _progress = Math.Clamp(value, 0, 1);
        }
    }

    public void Complete(string? encoder) => Finish(ExportState.Done, encoder: encoder);

    public void Fail(string error) => Finish(ExportState.Failed, error: error);

    /// <summary>Arrête l'encodage ; l'état passe aussitôt à annulé, sans attendre ffmpeg.</summary>
    public void Cancel()
    {
        Finish(ExportState.Cancelled);
        _cts.Cancel();
    }

    public ExportJobDto ToDto()
    {
        lock (_lock)
            return new ExportJobDto(Id, Format, _state, _progress, FileName, _savePath, _encoder, _error);
    }

    /// <summary>Le premier état final l'emporte : un export annulé ne devient pas « fini » parce que ffmpeg a terminé juste avant.</summary>
    private void Finish(ExportState state, string? encoder = null, string? error = null)
    {
        lock (_lock)
        {
            if (_state != ExportState.Running) return;
            _state = state;
            if (state == ExportState.Done) _progress = 1;
            _encoder = encoder;
            _error = error;
        }
    }
}
