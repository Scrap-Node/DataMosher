using DataGlitchCore.Core;
using DataMosher.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;

namespace DataMosher.Ui.Pages;

public partial class Home : IDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private const long MaxUploadBytes = 300L * 1024 * 1024;

    /// <summary>Cap RAM réglable par le curseur du module Fichier, en Mo — il
    /// borne le chargement de l'AVI ISSU DE LA CONVERSION ffmpeg, pas le flux
    /// d'upload brut (voir <see cref="MaxUploadBytes"/>, qui reste fixe : le
    /// conteneur importé peut être bien plus petit que la vidéo d'origine).</summary>
    private int _maxBytesMb = (int)(FileBuffer.DefaultMaxBytes / (1024 * 1024));
    private static readonly int MaxBytesMbCeiling = (int)(FileBuffer.MaxSupportedBytes / (1024 * 1024) / 50 * 50);
    private long MaxBytes => _maxBytesMb * 1024L * 1024L;

    // GUID "N" : à la fois le nom du dossier de session ET le sessionId
    // enregistré auprès de PlaybackEndpoints (voir OnInitialized) — jamais
    // devinable, donc jamais besoin d'être tenu secret pour rester sûr.
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private string _sessionDir => Path.Combine(Path.GetTempPath(), "DataMosher", _sessionId);

    private FfmpegRunner? _runner;
    private FileBuffer? _buffer;
    private IReadOnlyList<VideoFrame>? _frames;
    private MoshScript _script = new();
    private OperationJournal? _journal;
    private string? _sourceAviPath;

    // Un dossier PAR IMPORT sous _sessionDir, et un identifiant repris dans
    // les clés de cache et les URL de lecture. Les clés ne dépendent sinon que
    // de la position et du script ("f12", hash du script vide…) : réimporter
    // une autre vidéo dans la même session ressortait les images de la
    // précédente, d'autant que les URL de lecture sont servies "immutable"
    // (voir PlaybackEndpoints) — le navigateur ne les redemandait même pas.
    private string _mediaId = "";
    private string? _mediaDir;
    private string? _fileName;
    private FrameCache? _origCache;
    private FrameCache? _moshCache;

    // Chemin roulant UNIQUE pour l'AVI moshé rendu, plutôt qu'un fichier par
    // état distinct visité (le montage seul avait déjà quelques états ; une
    // fois la destruction d'octets dans la boucle, chaque passe produirait
    // un nouvel AVI complet sans jamais en jeter aucun). Re-rendu seulement
    // quand le hash combiné change.
    private string? _lastRenderedHash;

    // Tout ce qui écrit OU lit MoshedAviPath passe par ce verrou. Les
    // gestionnaires Blazor s'entrelacent à chaque await : sans lui, deux clics
    // rapprochés (supprimer puis restaurer une I-frame) réécrivaient le fichier
    // roulant pendant que ffmpeg en extrayait encore une image pour l'état
    // précédent — image alors mise en cache sous la mauvaise clé pour toute la
    // session, d'où un aperçu "non moshé" alors que la frame était supprimée.
    private readonly SemaphoreSlim _renderGate = new(1, 1);

    // Dernier rafraîchissement d'aperçu demandé : un rafraîchissement qui
    // obtient le verrou alors qu'un plus récent attend derrière lui laisse ce
    // dernier travailler sur l'état à jour plutôt que de rendre un état déjà
    // dépassé.
    private int _previewTicket;

    private int _currentFrame;
    private ViewWindow _view = ViewWindow.Full;
    private bool _redraw;

    private bool _importing;
    private bool _previewBusy;
    private string? _error;
    private DotNetObjectReference<Home>? _selfRef;

    private int _importGop = 12;
    private int _duplicateTimes = 8;

    // ---------- destruction d'octets ----------

    private readonly DestructionOptions _destOpts = new();
    private int _densityPct = 30;
    private int _destBlockSize = 64;
    private int _xorMask = 0xFF;
    private int _fixedVal = 0xFF;
    private bool _seedFixed;
    private int _seedValue = 1234;
    private FrameScope _destScope = FrameScope.All;

    // Quelles frames une région destructible a réellement touchées, tenu à
    // jour PAR ACTION (Détruire/Annuler/Refaire/Reset), jamais recalculé à
    // chaque redraw : un balayage de tout l'historique à chaque zoom/pan
    // serait O(frames × edits) pour rien.
    private bool[]? _bentFrames;

    // ---------- lecture (séquence de JPEG, voir le plan §7) ----------

    private string OrigClipId => $"orig-{_mediaId}";

    // Au-delà de ce nombre de frames de SORTIE, seule une fenêtre centrée
    // sur la tête de lecture est extraite/jouée (garde-fou volume du plan) —
    // sans ça, un long clip remplirait le disque de session à chaque
    // édition et un navigateur peinerait à préchager le clip entier.
    private const int MaxPlaybackFrames = 1200;

    private int _playbackSpeedPct = 100;
    private bool _playbackLoop = true;
    private bool _playbackBusy;
    private string? _playbackError;

    // Fenêtre demi-ouverte [Start, End) en INDICE DE SORTIE (pas en n° de
    // frame source) — c'est l'espace dans lequel AviWriter.MapToOutputFrameNumbers
    // énumère, et donc celui dans lequel FfmpegFrames.ExtractAllAsync nomme
    // ses fichiers quand on lui passe une plage.
    private readonly record struct PlaybackWindow(int Start, int End)
    {
        public int Length => End - Start;
    }

    private static PlaybackWindow ComputePlaybackWindow(int totalOutputFrames, int centerOutputIndex)
    {
        if (totalOutputFrames <= MaxPlaybackFrames) return new PlaybackWindow(0, totalOutputFrames);
        int half = MaxPlaybackFrames / 2;
        int start = Math.Clamp(centerOutputIndex - half, 0, totalOutputFrames - MaxPlaybackFrames);
        return new PlaybackWindow(start, start + MaxPlaybackFrames);
    }

    private bool CanPlay => _frames is not null && _buffer is not null && _runner is not null && _sourceAviPath is not null;

    private string PlaybackReadout
    {
        get
        {
            if (_frames is null || _buffer is null) return "";
            var mapped = AviWriter.MapToOutputFrameNumbers(_frames, _script);
            double fps = AviIndex.ReadFrameRate(_buffer);
            string window = mapped.Count > MaxPlaybackFrames
                ? $" · fenêtré ({MaxPlaybackFrames} frames autour de la tête de lecture)"
                : "";
            return $"{mapped.Count} frame(s) de sortie · {fps:0.#} im/s{window}";
        }
    }

    /// <summary>Prépare (extraction JPEG, à la demande seulement — jamais en
    /// arrière-plan pendant qu'on règle un curseur) le clip courant et
    /// renvoie tout ce dont le lecteur JS a besoin pour jouer sans plus
    /// jamais rappeler .NET tant que la lecture continue (voir
    /// dataMosher.js : le playhead est piloté côté JS pendant la lecture,
    /// .NET n'est resynchronisé qu'à la pause via OnPlayheadMoved).</summary>
    private async Task<object> PreparePlaybackAsync()
    {
        if (_buffer is null || _frames is null || _runner is null || _sourceAviPath is null)
            throw new InvalidOperationException("Aucune vidéo chargée.");

        await _renderGate.WaitAsync();
        try
        {
            return await PreparePlaybackLockedAsync();
        }
        finally
        {
            _renderGate.Release();
        }
    }

    private async Task<object> PreparePlaybackLockedAsync()
    {
        // Revérifié sous le verrou : un import a pu remplacer la session
        // pendant l'attente.
        if (_buffer is null || _frames is null || _runner is null || _sourceAviPath is null)
            throw new InvalidOperationException("Aucune vidéo chargée.");

        string hash = ComputeCombinedHash();
        await EnsureMoshedRenderAsync(hash);

        var mapped = AviWriter.MapToOutputFrameNumbers(_frames, _script);
        if (mapped.Count == 0)
            throw new InvalidOperationException("Rien à lire : toutes les frames sont supprimées.");

        int centerOutput = AviWriter.FindOutputIndex(mapped, _currentFrame);
        if (centerOutput < 0) centerOutput = 0;
        var window = ComputePlaybackWindow(mapped.Count, centerOutput);

        // Frames ORIGINALES : extraites une seule fois par import — source.avi
        // ne change jamais, jamais besoin de refenêtrer ni de réextraire.
        string origDir = PlaybackEndpoints.PlaybackDirectory(_sessionDir, OrigClipId, "orig");
        if (!Directory.Exists(origDir) || !Directory.EnumerateFiles(origDir, "*.jpg").Any())
            await FfmpegFrames.ExtractAllAsync(_runner, _sourceAviPath, origDir);

        // Frames MOSHÉES : une extraction par (hash, fenêtre) distincts —
        // jamais évincées pendant la session, même compromis déjà accepté
        // pour _origCache/_moshCache (FrameCache), borné par le nombre
        // d'états distincts réellement visités en jouant.
        bool windowed = window.Length < mapped.Count;
        string moshClipId = windowed ? $"{_mediaId}-{hash}-w{window.Start}" : $"{_mediaId}-{hash}";
        string moshDir = PlaybackEndpoints.PlaybackDirectory(_sessionDir, moshClipId, "mosh");
        if (!Directory.Exists(moshDir) || !Directory.EnumerateFiles(moshDir, "*.jpg").Any())
        {
            await FfmpegFrames.ExtractAllAsync(
                _runner, MoshedAviPath, moshDir,
                rangeStart: windowed ? window.Start : null,
                rangeEndExclusive: windowed ? window.End : null);
        }

        var windowMapped = new int[window.Length];
        for (int i = 0; i < window.Length; i++) windowMapped[i] = mapped[window.Start + i];

        return new
        {
            sessionId = _sessionId,
            origClipId = OrigClipId,
            moshClipId,
            start = window.Start,
            end = window.End,
            mapped = windowMapped,
            fps = AviIndex.ReadFrameRate(_buffer),
            speed = _playbackSpeedPct / 100.0,
            loop = _playbackLoop,
        };
    }

    private async Task PlayPauseAsync()
    {
        if (!CanPlay) return;
        _playbackError = null;
        _playbackBusy = true;
        StateHasChanged();
        try
        {
            var payload = await PreparePlaybackAsync();
            await JS.InvokeVoidAsync("dataGlitch.togglePlayback", payload);
        }
        catch (Exception ex)
        {
            _playbackError = ex.Message;
        }
        finally
        {
            _playbackBusy = false;
            StateHasChanged();
        }
    }

    private Task OnPlaybackSpeedChangedAsync() =>
        JS.InvokeVoidAsync("dataGlitch.setPlaybackSpeed", _playbackSpeedPct / 100.0).AsTask();

    private Task OnPlaybackLoopChangedAsync() =>
        JS.InvokeVoidAsync("dataGlitch.setPlaybackLoop", _playbackLoop).AsTask();

    /// <summary>Déplace UNIQUEMENT la tête de lecture — contrairement à
    /// <see cref="OnFrameClicked"/>, ne bascule jamais la suppression d'une
    /// I-frame. Appelé par dataMosher.js au moment de la pause (fin de
    /// lecture, boucle désactivée arrivée au bout, ou pas-à-pas au clavier
    /// en pause) : pendant la lecture elle-même, le playhead reste piloté
    /// côté JS, un aller-retour .NET par frame étant intenable à 25 im/s.</summary>
    [JSInvokable]
    public async Task OnPlayheadMoved(int sourceFrame)
    {
        if (_frames is null || _frames.Count == 0) return;
        _currentFrame = Math.Clamp(sourceFrame, 0, _frames.Count - 1);
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    // ---------- repli des modules ----------

    private enum Sec { Fichier, Selection, Destruction, Lecture }

    private readonly HashSet<Sec> _collapsed = new();

    private bool IsOpen(Sec s) => !_collapsed.Contains(s);
    private string Open(Sec s) => IsOpen(s) ? "open" : "";
    private void Toggle(Sec s) { if (!_collapsed.Remove(s)) _collapsed.Add(s); }

    // ---------- état dérivé ----------

    private VideoFrame? CurrentFrameInfo => _frames?.FirstOrDefault(f => f.Number == _currentFrame);

    private MoshOperation? CurrentFrameOp =>
        _frames is null ? null : _script.EffectivePlan().GetValueOrDefault(_currentFrame);

    private static string Pct(int value, int min, int max)
    {
        if (max <= min) return "0%";
        double t = (value - (double)min) / (max - min);
        return (Math.Clamp(t, 0, 1) * 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "%";
    }

    // ---------- import ----------

    private async Task OnFileSelected(InputFileChangeEventArgs e)
    {
        _error = null;
        _importing = true;
        StateHasChanged();

        string mediaId = Guid.NewGuid().ToString("N")[..12];
        string mediaDir = Path.Combine(_sessionDir, mediaId);
        try
        {
            _runner ??= FfmpegRunner.Resolve(AppContext.BaseDirectory);
            Directory.CreateDirectory(mediaDir);

            var file = e.File;
            // Vérifié ici plutôt que laissé à OpenReadStream, qui lève une
            // IOException en anglais ("Supplied file with size…").
            if (file.Size > MaxUploadBytes)
            {
                throw new InvalidOperationException(
                    $"le fichier pèse {file.Size / (1024.0 * 1024.0):0} Mo, au-delà de la limite d'import " +
                    $"({MaxUploadBytes / (1024 * 1024)} Mo).");
            }
            string rawPath = Path.Combine(mediaDir, "upload" + Path.GetExtension(file.Name));
            await using (var fs = File.Create(rawPath))
            await using (var stream = file.OpenReadStream(MaxUploadBytes))
            {
                await stream.CopyToAsync(fs);
            }

            string aviPath = Path.Combine(mediaDir, "source.avi");
            await FfmpegImport.ImportAsync(_runner, rawPath, aviPath, new ImportOptions { GopSize = _importGop });
            File.Delete(rawPath);

            // Contrairement à un WAV, un AVI coupé au cap est inexploitable :
            // son index de frames (idx1) est en fin de fichier, et AviIndex
            // échouait sur un "Structure RIFF invalide" sans rapport apparent
            // avec le cap. On refuse donc en amont, en le disant.
            long aviSize = new FileInfo(aviPath).Length;
            if (aviSize > MaxBytes)
            {
                throw new InvalidOperationException(
                    $"la vidéo convertie pèse {aviSize / (1024.0 * 1024.0):0} Mo, au-delà du cap RAM ({_maxBytesMb} Mo). " +
                    "Relève le cap, ou importe un extrait plus court.");
            }
            var buffer = FileBuffer.Load(aviPath, MaxBytes);
            var frames = AviIndex.Parse(buffer);
            if (frames.Count == 0)
                throw new InvalidOperationException("Aucune frame vidéo trouvée après import.");

            // Bascule sous le verrou de rendu : un aperçu de la vidéo
            // précédente en cours de rendu finit sur SES fichiers, jamais sur
            // un mélange des deux.
            string? previousMediaDir;
            await _renderGate.WaitAsync();
            try
            {
                previousMediaDir = _mediaDir;
                _mediaId = mediaId;
                _mediaDir = mediaDir;
                _buffer = buffer;
                _frames = frames;
                _sourceAviPath = aviPath;
                _fileName = file.Name;
                _script = new MoshScript();
                _journal = new OperationJournal(buffer);
                _bentFrames = new bool[frames.Count];
                _lastRenderedHash = null;
                _currentFrame = 0;
                _view = ViewWindow.Full;
                _origCache = new FrameCache(Path.Combine(mediaDir, "cache-orig"));
                _moshCache = new FrameCache(Path.Combine(mediaDir, "cache-mosh"));
            }
            finally
            {
                _renderGate.Release();
            }
            TryDeleteDirectory(previousMediaDir);
            // Clips de lecture de la vidéo précédente : leurs identifiants
            // portent l'ancien _mediaId, plus aucune URL ne peut les viser.
            TryDeleteDirectory(Path.Combine(_sessionDir, "playback"));

            await JS.InvokeVoidAsync("dataGlitch.reset");
            _redraw = true;
            await RefreshPreviewImagesAsync();
        }
        catch (Exception ex)
        {
            // La vidéo déjà chargée (et son montage) reste intacte : l'import
            // raté n'a écrit que dans son propre dossier, jeté ici.
            _error = $"Import impossible : {ex.Message}";
            if (_mediaDir != mediaDir) TryDeleteDirectory(mediaDir);
        }
        finally
        {
            _importing = false;
            StateHasChanged();
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (path is null) return;
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { /* nettoyage best-effort (fichier encore ouvert sous Windows) */ }
        catch (UnauthorizedAccessException) { /* nettoyage best-effort */ }
    }

    // ---------- édition ----------

    [JSInvokable]
    public async Task OnFrameClicked(int frameIndex)
    {
        if (_frames is null || _frames.Count == 0) return;
        _currentFrame = Math.Clamp(frameIndex, 0, _frames.Count - 1);
        if (_frames[_currentFrame].IsKeyframe)
            ToggleDeleteCurrent();
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private void ToggleDeleteCurrent()
    {
        if (CurrentFrameOp is DeleteFrame) _script.Apply(new ClearFrame(_currentFrame));
        else _script.Apply(new DeleteFrame(_currentFrame));
    }

    private async Task ToggleDeleteCurrentAsync()
    {
        if (CurrentFrameInfo is not { IsKeyframe: true }) return;
        ToggleDeleteCurrent();
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task ApplyDuplicateAsync()
    {
        if (CurrentFrameInfo is not { IsKeyframe: false }) return;
        _script.Apply(new DuplicateFrame(_currentFrame, Math.Max(2, _duplicateTimes)));
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task ClearCurrentEditAsync()
    {
        if (CurrentFrameOp is null) return;
        _script.Apply(new ClearFrame(_currentFrame));
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task UndoAsync()
    {
        _script.Undo();
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task RedoAsync()
    {
        _script.Redo();
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task ResetScriptAsync()
    {
        _script.ResetAll();
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task ExportAsync()
    {
        if (_buffer is null) return;
        try
        {
            var bytes = AviWriter.Render(_buffer, _script);
            string name = Path.GetFileNameWithoutExtension(_fileName ?? "export") + "-moshed.avi";
            using var streamRef = new DotNetStreamReference(new MemoryStream(bytes));
            await JS.InvokeVoidAsync("dataGlitch.download", name, streamRef);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
    }

    // ---------- destruction d'octets (couche séparée du montage : son propre
    // historique, ses propres boutons — jamais mélangée à _script) ----------

    /// <summary>Masque courant, pour l'aperçu ("N région(s)...") ET pour la
    /// passe elle-même : reconstruit à chaque appel plutôt que mis en cache,
    /// pour refléter tout de suite un changement de portée ou de frame
    /// courante.</summary>
    private DestructionMask? DestMask => _frames is null ? null : AviRegions.Build(_frames, _destScope, _currentFrame);

    private bool CanDestroy => DestMask is { Regions.Count: > 0 };

    /// <summary>Taille de bloc réellement appliquée : le moteur la relève au
    /// minimum utile de l'opérateur (Inversion ≥ 2, Répétition ≥ 5), en deçà
    /// duquel il ne changerait aucun octet.</summary>
    private int EffectiveBlockSize =>
        Math.Max(DestructionEngine.MinBlockSize(_destOpts.Operator), Math.Clamp(_destBlockSize, 1, 512));

    private string DestructionReadout
    {
        get
        {
            var mask = DestMask;
            if (mask is null || mask.Regions.Count == 0) return "Rien à détruire dans cette portée.";
            int block = EffectiveBlockSize;
            int blocks = mask.Regions.Sum(r => (r.Length + block - 1) / block);
            return $"{mask.Regions.Count} région(s) · {Fmt(mask.TotalBytes)} · ~{blocks} bloc(s) candidat(s)";
        }
    }

    private async Task ApplyDestructionAsync()
    {
        if (_buffer is null || _frames is null || _journal is null) return;
        var mask = DestMask;
        if (mask is null || mask.Regions.Count == 0) return;

        _destOpts.Density = _densityPct / 100.0;
        _destOpts.BlockSize = Math.Clamp(_destBlockSize, 1, 512);
        _destOpts.Seed = _seedFixed ? _seedValue : null;
        _destOpts.XorMask = (byte)_xorMask;
        _destOpts.FixedValue = (byte)_fixedVal;

        var batch = DestructionEngine.BuildBatch(_buffer, _destOpts, mask);
        if (batch.EditCount == 0) return; // densité trop basse pour cette portée : rien à faire

        _journal.Apply(batch);
        MarkBentFramesInto(_bentFrames!, batch); // additif : Apply ne fait qu'ajouter à l'historique
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task UndoDestructionAsync()
    {
        if (_journal is null) return;
        _journal.Undo();
        RecomputeBentFrames(); // un undo peut retirer la SEULE marque d'une frame : pas additif, on refait tout depuis l'historique restant
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task RedoDestructionAsync()
    {
        if (_journal is null) return;
        _journal.Redo();
        RecomputeBentFrames();
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private async Task ResetDestructionAsync()
    {
        _journal?.ResetAll(); // remet aussi le buffer à l'original — sans ça, un buffer bendé resterait bendé avec un historique vide
        RecomputeBentFrames();
        _redraw = true;
        await RefreshPreviewImagesAsync();
    }

    private void MarkBentFramesInto(bool[] marks, DestructionBatch batch)
    {
        if (_frames is null) return;
        foreach (var edit in batch.Edits)
        {
            var owner = _frames.FirstOrDefault(f => edit.Offset >= f.DestroyableStart && edit.Offset < f.DestroyableStart + f.DestroyableLength);
            if (owner is not null) marks[owner.Number] = true;
        }
    }

    private void RecomputeBentFrames()
    {
        if (_frames is null || _journal is null) { _bentFrames = null; return; }
        var marks = new bool[_frames.Count];
        foreach (var batch in _journal.History) MarkBentFramesInto(marks, batch);
        _bentFrames = marks;
    }

    private static string OperatorLabel(DestructionOperator op) => op switch
    {
        DestructionOperator.Zero => "Zéro (trous)",
        DestructionOperator.Fixed => "Valeur fixe",
        DestructionOperator.Xor => "XOR (bruit réversible)",
        DestructionOperator.BitShift => "Rotation de bits",
        DestructionOperator.Reverse => "Inversion du bloc",
        DestructionOperator.ShiftBlock => "Écho / traînée",
        DestructionOperator.DuplicateBlock => "Répétition de motif",
        _ => op.ToString(),
    };

    private static string Fmt(long bytes)
    {
        if (bytes < 1024) return $"{bytes} o";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} Ko";
        return $"{bytes / (1024.0 * 1024.0):0.0} Mo";
    }

    // ---------- aperçu avant/après ----------

    private async Task RefreshPreviewImagesAsync()
    {
        if (_buffer is null || _frames is null || _runner is null ||
            _origCache is null || _moshCache is null || _sourceAviPath is null)
        {
            return;
        }

        int ticket = ++_previewTicket;
        _previewBusy = true;
        StateHasChanged();
        await _renderGate.WaitAsync();
        try
        {
            if (ticket != _previewTicket) return; // un rafraîchissement plus récent attend : il rendra l'état à jour
            await RefreshPreviewImagesLockedAsync();
        }
        finally
        {
            _renderGate.Release();
            if (ticket == _previewTicket)
            {
                _previewBusy = false;
                StateHasChanged();
            }
        }
    }

    private async Task RefreshPreviewImagesLockedAsync()
    {
        // Revérifié sous le verrou : un import a pu remplacer la session
        // pendant l'attente.
        if (_buffer is null || _frames is null || _runner is null ||
            _origCache is null || _moshCache is null || _sourceAviPath is null)
        {
            return;
        }

        try
        {
            string origKey = $"f{_currentFrame}";
            if (!_origCache.TryGet(origKey, out string origPath))
            {
                origPath = _origCache.Reserve(origKey);
                await FfmpegThumbnails.ExtractFrameByIndexAsync(_runner, _sourceAviPath, _currentFrame, origPath);
            }
            await SendImageAsync("orig", origPath);

            var mapped = AviWriter.MapToOutputFrameNumbers(_frames, _script);
            int outputIndex = AviWriter.FindOutputIndex(mapped, _currentFrame);
            if (outputIndex < 0)
            {
                await JS.InvokeVoidAsync("dataGlitch.clearImage", "mosh");
            }
            else
            {
                // Hash combiné (montage + destruction d'octets) : le montage
                // seul ne suffit plus depuis que la destruction peut changer
                // le buffer sans toucher _script — voir ComputeCombinedHash.
                string hash = ComputeCombinedHash();
                string moshKey = $"{hash}-{outputIndex}";
                if (!_moshCache.TryGet(moshKey, out string moshImgPath))
                {
                    moshImgPath = _moshCache.Reserve(moshKey);
                    await EnsureMoshedRenderAsync(hash);
                    await FfmpegThumbnails.ExtractFrameByIndexAsync(_runner, MoshedAviPath, outputIndex, moshImgPath);
                }
                await SendImageAsync("mosh", moshImgPath);
            }
            _error = null;
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
    }

    private async Task SendImageAsync(string kind, string jpegPath)
    {
        var bytes = await File.ReadAllBytesAsync(jpegPath);
        using var streamRef = new DotNetStreamReference(new MemoryStream(bytes));
        await JS.InvokeVoidAsync("dataGlitch.setImage", kind, streamRef);
    }

    /// <summary>Combine <see cref="MoshScript.ComputeHash"/> (le montage)
    /// avec un hash du journal d'octets (la destruction) : les deux couches
    /// modifient indépendamment ce que le rendu moshé doit montrer, la clé
    /// de cache doit donc dépendre des deux — s'en tenir au seul
    /// ComputeHash du script servirait un aperçu périmé dès qu'une passe de
    /// destruction est appliquée sans toucher au montage.</summary>
    private string ComputeCombinedHash() => $"{_script.ComputeHash()}-{ComputeJournalHash()}";

    // Chemin ROULANT unique : un fichier par état distinct visité aurait
    // accumulé un AVI complet à chaque édition, jamais nettoyé avant la fin
    // de session.
    private string MoshedAviPath => Path.Combine(_mediaDir ?? _sessionDir, "mosh.avi");

    /// <summary>Garde <see cref="MoshedAviPath"/> aligné sur <paramref
    /// name="hash"/> — factorisé entre l'aperçu image-par-image
    /// (<see cref="RefreshPreviewImagesAsync"/>) et la préparation de
    /// lecture (<see cref="PreparePlaybackAsync"/>), qui ont toutes les deux
    /// besoin du même rendu à jour sans jamais le refaire deux fois pour le
    /// même hash. À n'appeler que sous <see cref="_renderGate"/>.</summary>
    private async Task EnsureMoshedRenderAsync(string hash)
    {
        if (_buffer is null || _lastRenderedHash == hash) return;
        var bytes = AviWriter.Render(_buffer, _script);
        // Invalidé AVANT d'écrire : une écriture interrompue laisserait sinon
        // un fichier tronqué que l'ancien hash ferait passer pour à jour.
        _lastRenderedHash = null;
        await File.WriteAllBytesAsync(MoshedAviPath, bytes);
        _lastRenderedHash = hash;
    }

    // Identité de chaque passe appliquée, attribuée une fois pour toutes :
    // annuler/refaire remettent en jeu les MÊMES objets DestructionBatch, donc
    // revenir à un état déjà rendu retrouve sa clé de cache. L'ancienne clé
    // (libellé + bornes + nombre d'octets) ignorait le masque XOR, la valeur
    // fixe, la rotation et l'écho : deux passes différentes sur les mêmes
    // blocs avaient la même clé, et l'aperçu restait sur l'ancien rendu.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DestructionBatch, string> _batchIds = new();
    private long _batchSeq;

    private string BatchId(DestructionBatch batch) =>
        _batchIds.GetValue(batch, _ => (++_batchSeq).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private string ComputeJournalHash()
    {
        if (_journal is null || !_journal.CanUndo) return "0";
        string text = string.Join('|', _journal.History.Select(BatchId));
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash)[..16];
    }

    // ---------- zoom temporel (une frame = une unité) ----------

    private double MinViewSpan() =>
        _frames is { Count: > 0 } ? Math.Max(ViewWindow.DefaultMinSpan, 1.0 / _frames.Count) : ViewWindow.DefaultMinSpan;

    [JSInvokable]
    public void OnZoom(double anchor, double factor)
    {
        if (_frames is null || _frames.Count == 0) return;
        _view = _view.ZoomAt(anchor, factor, MinViewSpan());
        _redraw = true;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnPan(double delta)
    {
        _view = _view.PanBy(delta);
        _redraw = true;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnRecentre(double fileFraction)
    {
        _view = _view.CenteredOn(fileFraction);
        _redraw = true;
        StateHasChanged();
    }

    private void ZoomIn() { _view = _view.ZoomAt(_view.Start + _view.Span / 2, 2.0, MinViewSpan()); _redraw = true; }
    private void ZoomOut() { _view = _view.ZoomAt(_view.Start + _view.Span / 2, 0.5, MinViewSpan()); _redraw = true; }
    private void ZoomAll() { _view = ViewWindow.Full; _redraw = true; }

    private string SpanLabel
    {
        get
        {
            if (_frames is not { Count: > 0 }) return "—";
            int visible = Math.Max(1, (int)Math.Round(_view.Span * _frames.Count));
            return $"{visible} frame(s)";
        }
    }

    // ---------- rendu ----------

    /// <summary>Enregistre la session pour PlaybackEndpoints avant que
    /// quiconque puisse en avoir besoin — _sessionDir/_sessionId ne changent
    /// jamais pendant la durée de vie du composant, donc pas besoin
    /// d'attendre un import réussi : une requête sur une session enregistrée
    /// mais encore vide échoue simplement en 404 (aucun fichier), jamais sur
    /// autre chose.</summary>
    protected override void OnInitialized() => PlaybackEndpoints.Register(_sessionId, _sessionDir);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            _selfRef = DotNetObjectReference.Create(this);
            await JS.InvokeVoidAsync("dataGlitch.init", _selfRef);
        }

        if (_redraw && _frames is not null)
        {
            _redraw = false;
            await JS.InvokeVoidAsync("dataGlitch.render", BuildTimelinePayload());
        }
    }

    private object BuildTimelinePayload()
    {
        var plan = _script.EffectivePlan();
        var ticks = _frames!.Select(f =>
        {
            string? edit = null;
            if (plan.TryGetValue(f.Number, out var op))
            {
                edit = op switch
                {
                    DeleteFrame => "deleted",
                    DuplicateFrame => "duplicated",
                    _ => null,
                };
            }
            bool bent = _bentFrames is not null && f.Number < _bentFrames.Length && _bentFrames[f.Number];
            return new { n = f.Number, isKeyframe = f.IsKeyframe, edit, bent };
        }).ToArray();

        return new
        {
            view = new { start = _view.Start, end = _view.End },
            frames = new { count = _frames!.Count, current = _currentFrame, ticks },
        };
    }

    public void Dispose()
    {
        _selfRef?.Dispose();
        PlaybackEndpoints.Unregister(_sessionId);
        try
        {
            if (Directory.Exists(_sessionDir)) Directory.Delete(_sessionDir, recursive: true);
        }
        catch (IOException) { /* nettoyage best-effort */ }
        catch (UnauthorizedAccessException) { /* nettoyage best-effort */ }
    }
}
