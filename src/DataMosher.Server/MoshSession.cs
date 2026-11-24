using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DataGlitchCore.Core;
using DataMosher.Core;

namespace DataMosher.Server;

/// <summary>
/// Une vidéo importée et tout ce qui la suit : l'AVI source, le montage
/// (<see cref="SequenceScript"/>) et la destruction d'octets (son propre journal),
/// les aperçus et les clips de lecture, rangés dans un dossier temporaire qui
/// lui appartient. Toutes les opérations passent une à une par
/// <see cref="Gate"/> : rendu de l'AVI moshé et extractions ffmpeg ne doivent
/// jamais se croiser.
/// </summary>
public sealed class MoshSession : IDisposable
{
    /// <summary>
    /// Au-delà de ce nombre de frames de sortie, seule une fenêtre centrée sur
    /// la tête de lecture est extraite et jouée : un long clip remplirait sinon
    /// le disque à chaque édition, et un navigateur peinerait à le précharger.
    /// </summary>
    public const int MaxPlaybackFrames = 1200;

    /// <summary>Copies d'un même collage, au plus : comme la duplication.</summary>
    public const int MaxPasteTimes = 40;

    private const long Mb = 1024L * 1024L;

    private readonly FfmpegRunner _runner;
    private readonly FrameCache _origCache;
    private readonly FrameCache _moshCache;

    private string? _lastRenderedHash;

    /// <summary>La structure de l'AVI, relevée au premier rendu : les passes n'y touchent jamais.</summary>
    private AviLayout? _layout;

    public MoshSession(
        string id, string directory, string fileName, FileBuffer buffer, IReadOnlyList<VideoFrame> frames,
        string sourceAviPath, int maxMb, double fps, FfmpegRunner runner, int maxUndoSteps = 20)
    {
        Id = id;
        Directory = directory;
        FileName = fileName;
        Buffer = buffer;
        Frames = frames;
        SourceAviPath = sourceAviPath;
        MaxMb = maxMb;
        _runner = runner;
        // au-delà de maxUndoSteps passes (D7), les plus anciennes fusionnent, leurs frames touchées comprises
        Journal = new OperationJournal(buffer, new JournalOptions
        {
            MaxUndoSteps = maxUndoSteps,
            MergeAppData = BentFrames.Merger(frames.Count),
        });
        Bent = new bool[frames.Count];
        Fps = fps;
        _origCache = new FrameCache(Path.Combine(directory, "cache-orig"));
        _moshCache = new FrameCache(Path.Combine(directory, "cache-mosh"));
    }

    public string Id { get; }
    public string Directory { get; }
    public string FileName { get; }
    public FileBuffer Buffer { get; }
    public IReadOnlyList<VideoFrame> Frames { get; }
    public string SourceAviPath { get; }
    public int MaxMb { get; }
    public double Fps { get; }
    public SequenceScript Script { get; } = new();
    public OperationJournal Journal { get; }
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>
    /// Frames touchées par une passe de destruction, tenues à jour à chaque
    /// action plutôt que recalculées à chaque rendu.
    /// </summary>
    public bool[] Bent { get; private set; }

    internal long LastUse { get; set; }

    /// <summary>L'AVI moshé : un seul fichier, réécrit quand l'état change.</summary>
    private string MoshedAviPath => Path.Combine(Directory, "mosh.avi");

    // ---------- état ----------

    /// <summary>
    /// Le montage et la destruction modifient chacun ce que montre le rendu
    /// moshé : la clé de cache dépend des deux.
    /// </summary>
    public string CombinedHash() => $"{MontageHash()}-{JournalHash()}";

    /// <summary>
    /// Le montage par ce qu'il produit, son plan, et non par l'historique qui
    /// y mène : supprimer puis restaurer une I-frame retrouve la clé, donc le
    /// rendu et les aperçus déjà faits, au lieu de tout refaire pour une
    /// sortie identique. Sans montage, la même clé qu'avant
    /// (<see cref="SequenceScript.ComputeHash"/> d'un script vide).
    /// </summary>
    private string MontageHash()
    {
        var plan = Script.EffectivePlan();
        var text = new StringBuilder();
        foreach (var (frame, op) in plan.Units.OrderBy(p => p.Key))
        {
            text.Append(op switch
            {
                DeleteUnit => string.Create(CultureInfo.InvariantCulture, $"D{frame};"),
                RepeatUnit r => string.Create(CultureInfo.InvariantCulture, $"R{frame}x{r.Times};"),
                _ => throw new InvalidOperationException($"Opération de montage inattendue dans le plan : {op}."),
            });
        }
        foreach (var (after, pastes) in plan.Insertions.OrderBy(p => p.Key))
        {
            foreach (var p in pastes)
                text.Append(CultureInfo.InvariantCulture, $"I{after}:{p.First}+{p.Count}x{p.Times}{(p.SkipKeyUnits ? "p" : "")};");
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    /// <summary>
    /// Les passes en vigueur, par leur numéro (<see cref="DestructionBatch.Id"/>,
    /// donné par le journal) : annuler puis rétablir garde le numéro, donc
    /// revenir à un état déjà rendu retrouve sa clé de cache. Les passes
    /// fusionnées comptent par la dernière d'entre elles : une base seule,
    /// toutes les passes annulables annulées, n'est pas l'original.
    /// </summary>
    private string JournalHash()
    {
        if (!Journal.CanUndo && Journal.LastMergedId == 0) return "0";
        string text = Journal.LastMergedId.ToString(CultureInfo.InvariantCulture) + ":" +
                      string.Join('|', Journal.History.Select(b => b.Id.ToString(CultureInfo.InvariantCulture)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    // ---------- montage ----------

    /// <summary>La séquence de sortie de l'état courant : d'où vient chaque frame du rendu, et où elle joue.</summary>
    public SequenceOutput Output() => MoshSequence.Expand(Frames, Script);

    /// <summary>Supprime une I-frame, ou la restaure si elle l'était.</summary>
    public bool ToggleDelete(int frame)
    {
        if (!IsFrame(frame) || !Frames[frame].IsKeyframe) return false;
        if (Script.EffectivePlan().Units.GetValueOrDefault(frame) is DeleteUnit) Script.Apply(new ClearUnit(frame));
        else Script.Apply(new DeleteUnit(frame));
        return true;
    }

    /// <summary>Duplique une P-frame : l'effet de bloom.</summary>
    public bool Duplicate(int frame, int times)
    {
        if (!IsFrame(frame) || Frames[frame].IsKeyframe) return false;
        Script.Apply(new RepeatUnit(frame, Math.Clamp(times, 2, 40)));
        return true;
    }

    /// <summary>Retire l'édition portée par une frame, sans toucher à ce qui est collé après elle.</summary>
    public bool Clear(int frame)
    {
        if (!IsFrame(frame) || !Script.EffectivePlan().Units.ContainsKey(frame)) return false;
        Script.Apply(new ClearUnit(frame));
        return true;
    }

    /// <summary>
    /// Colle les frames <c>[first, first + count)</c>, telles qu'importées, juste
    /// après la frame <paramref name="after"/>, <paramref name="times"/> fois de
    /// suite : la vidéo s'allonge d'autant. Avec <paramref name="pFramesOnly"/>,
    /// les I-frames de la plage restent de côté, et seul le mouvement voyage.
    /// </summary>
    /// <exception cref="InvalidOperationException">Rien à coller (que des
    /// I-frames sans elles), ou un rendu qui dépasserait la taille maximale.</exception>
    public bool Paste(int after, int first, int count, int times, bool pFramesOnly)
    {
        if (!IsFrame(after) || !IsFrame(first) || count < 1 || first + count > Frames.Count) return false;
        var insert = new InsertUnits(after, first, count, Math.Clamp(times, 1, MaxPasteTimes), pFramesOnly);

        long added = insert.Times *
            insert.SourceUnits(MoshSequence.IsKeyframe(Frames)).Sum(u => MoshSequence.RenderedBytes(Frames[u]));
        if (added == 0)
            throw new InvalidOperationException("Rien à coller : la copie ne contient que des I-frames.");

        // Le cap borne aussi le rendu, réécrit sur disque à chaque changement d'état.
        long rendered = RenderedBytesEstimate(Output()) + added;
        if (rendered > MaxMb * Mb)
        {
            throw new InvalidOperationException(
                $"Collage refusé : le rendu passerait à {rendered / (double)Mb:0} Mo, au-delà de la taille maximale ({MaxMb} Mo). " +
                "Colle moins de frames, ou moins de fois.");
        }

        Script.Apply(insert);
        return true;
    }

    /// <summary>Retire tout ce qui est collé après une frame.</summary>
    public bool ClearPastes(int after)
    {
        if (!IsFrame(after) || !Script.EffectivePlan().Insertions.ContainsKey(after)) return false;
        Script.Apply(new ClearInsertions(after));
        return true;
    }

    /// <summary>Taille du rendu de <paramref name="output"/>, à quelques octets
    /// près : le fichier source, moins ses frames, plus celles de la sortie.</summary>
    private long RenderedBytesEstimate(SequenceOutput output) =>
        Buffer.Length
        - Frames.Sum(MoshSequence.RenderedBytes)
        + output.Slots.Sum(s => MoshSequence.RenderedBytes(Frames[s.Source]));

    // ---------- destruction d'octets ----------

    /// <summary>
    /// Taille de bloc réellement appliquée : le moteur la relève au minimum utile
    /// de l'opérateur, en deçà duquel il ne changerait aucun octet.
    /// </summary>
    /// <summary>Le fichier importé dépassait la taille maximale et a été coupé ; jamais pour un AVI, refusé plutôt.</summary>
    public bool Truncated => false;

    public static int EffectiveBlockSize(DestructionOperator op, int blockSize) =>
        Math.Max(DestructionEngine.MinBlockSize(op), Math.Clamp(blockSize, 1, 512));

    public DestructionMask Mask(FrameScope scope, int frame) => AviRegions.Build(Frames, scope, frame);

    public PassInfo? Destroy(FrameScope scope, int frame, DestructionOptions options)
    {
        var mask = Mask(scope, frame);
        if (mask.Regions.Count == 0) return null;
        // une passe sans écriture n'est pas appliquée : using supprime alors son segment
        using var batch = DestructionEngine.BuildBatch(Buffer, options, mask);
        if (batch.EditCount == 0) return null;

        // les frames touchées voyagent avec la passe (AppData) : annuler, rétablir
        // ou rouvrir les retrouve sans relire aucun segment
        var touched = BentFrames.Touched(Frames, batch.Runs());
        var info = Journal.Apply(batch, BentFrames.Encode(touched));
        BentFrames.Union(Bent, touched);
        return info;
    }

    /// <summary>
    /// Après un annuler, un rétablir ou un retour à l'original, les marques se
    /// refont depuis l'historique restant : l'union des frames touchées par
    /// chaque passe en vigueur, rangées avec elle, et par les passes
    /// fusionnées, rangées avec la base. Un annuler peut retirer la seule
    /// marque d'une frame.
    /// </summary>
    public void RecomputeBent()
    {
        var marks = Journal.MergedAppData is { } merged ? BentFrames.Decode(merged, Frames.Count) : new bool[Frames.Count];
        foreach (var pass in Journal.History)
        {
            if (pass.AppData is { } data) BentFrames.Union(marks, BentFrames.Decode(data, Frames.Count));
        }
        Bent = marks;
    }

    // ---------- aperçus ----------

    /// <summary>La frame source, en JPEG, mise en cache pour toute la session.</summary>
    public async Task<string> OriginalImageAsync(int frame, CancellationToken ct)
    {
        string key = $"f{frame}";
        if (_origCache.TryGet(key, out string path)) return path;
        path = _origCache.Reserve(key);
        await FfmpegThumbnails.ExtractFrameByIndexAsync(_runner, SourceAviPath, frame, path, ct);
        return path;
    }

    /// <summary>
    /// La même position dans le rendu moshé courant. Pour une frame supprimée,
    /// c'est la première frame survivante qui suit : elle joue à cette place,
    /// et c'est elle qui porte la bavure. Null seulement si la sortie est vide.
    /// </summary>
    /// <param name="slot">Le rang, parmi les frames qui jouent à cette position
    /// (copies d'une duplication, frames collées après elle), de celle à
    /// montrer. Hors bornes, la première.</param>
    public async Task<string?> MoshedImageAsync(int frame, int slot, CancellationToken ct)
    {
        var output = Output();
        int outputIndex = output.FindSlot(frame);
        if (outputIndex < 0) return null;
        if (slot > 0 && slot < output.CountAt(frame)) outputIndex += slot;

        string hash = CombinedHash();
        string key = $"{hash}-{outputIndex}";
        if (_moshCache.TryGet(key, out string path)) return path;
        path = _moshCache.Reserve(key);
        await EnsureMoshedRenderAsync(hash, ct);
        await FfmpegThumbnails.ExtractFrameByIndexAsync(_runner, MoshedAviPath, outputIndex, path, ct);
        return path;
    }

    /// <summary>
    /// Garde l'AVI moshé aligné sur l'état courant, sans jamais le refaire deux
    /// fois pour le même état.
    /// </summary>
    private async Task EnsureMoshedRenderAsync(string hash, CancellationToken ct)
    {
        if (_lastRenderedHash == hash) return;
        // Invalidé AVANT d'écrire : une écriture interrompue ne doit pas passer
        // pour à jour. Le rendu s'écrit en flux, sans être tenu en mémoire, et
        // tout ou rien : l'ancien mosh.avi reste en place jusqu'au dernier octet.
        _lastRenderedHash = null;
        // La structure relevée une fois, depuis les frames de l'import : un
        // rendu ne relit plus en-têtes ni index à travers les couches du buffer
        var layout = _layout ??= AviLayout.Read(Buffer, Frames);
        await ExportFile.WriteAsync(MoshedAviPath, (stream, c) => AviWriter.WriteAsync(Buffer, layout, Script, stream, c), ct);
        _lastRenderedHash = hash;
    }

    // ---------- lecture ----------

    /// <summary>
    /// Prépare la lecture autour d'une frame : les JPEG originaux (extraits une
    /// fois par import) et ceux du rendu moshé courant, dans la fenêtre jouée.
    /// </summary>
    public async Task<PlaybackDto> PreparePlaybackAsync(int frame, CancellationToken ct)
    {
        string hash = CombinedHash();
        await EnsureMoshedRenderAsync(hash, ct);

        var output = Output();
        if (output.Count == 0)
            throw new InvalidOperationException("Rien à lire : toutes les frames sont supprimées.");

        int center = Math.Max(0, output.FindSlot(frame));
        int start = 0, end = output.Count;
        if (output.Count > MaxPlaybackFrames)
        {
            start = Math.Clamp(center - MaxPlaybackFrames / 2, 0, output.Count - MaxPlaybackFrames);
            end = start + MaxPlaybackFrames;
        }

        string origDir = PlaybackDirectory("orig", "orig");
        if (!System.IO.Directory.Exists(origDir) || !System.IO.Directory.EnumerateFiles(origDir, "*.jpg").Any())
            await FfmpegFrames.ExtractAllAsync(_runner, SourceAviPath, origDir, ct: ct);

        bool windowed = end - start < output.Count;
        string moshClip = windowed ? $"{hash}-w{start}" : hash;
        string moshDir = PlaybackDirectory(moshClip, "mosh");
        if (!System.IO.Directory.Exists(moshDir) || !System.IO.Directory.EnumerateFiles(moshDir, "*.jpg").Any())
        {
            await FfmpegFrames.ExtractAllAsync(
                _runner, MoshedAviPath, moshDir,
                rangeStart: windowed ? start : null,
                rangeEndExclusive: windowed ? end : null,
                ct: ct);
        }

        // Le rang de chaque frame parmi celles qui jouent à sa position, compté
        // sur toute la sortie : une fenêtre peut commencer au milieu d'un collage.
        var slots = new int[output.Count];
        for (int i = 1; i < slots.Length; i++)
            slots[i] = output.Slots[i].Position == output.Slots[i - 1].Position ? slots[i - 1] + 1 : 0;

        var window = output.Slots.Skip(start).Take(end - start).ToArray();
        return new PlaybackDto(
            "orig", moshClip, start, end,
            window.Select(s => s.Source).ToArray(),
            window.Select(s => s.Position).ToArray(),
            slots[start..end],
            Fps);
    }

    /// <summary>Dossier des JPEG d'un clip : « orig » pour la source, le hash de l'état pour un rendu moshé.</summary>
    public string PlaybackDirectory(string clip, string kind) => Path.Combine(Directory, "playback", clip, kind);

    // ---------- export ----------

    /// <summary>L'export en cours ou le dernier fini : un seul à la fois par vidéo.</summary>
    public ExportJob? Export { get; private set; }

    private string ExportsDirectory => Path.Combine(Directory, "exports");

    /// <summary>Le nom proposé : <c>clip-moshed.mp4</c>, ou <c>clip-moshed.avi</c>.</summary>
    public static string ExportName(string sourceName, ExportFormat format)
    {
        string stem = Path.GetFileNameWithoutExtension(sourceName);
        if (string.IsNullOrWhiteSpace(stem)) stem = "sans-titre";
        return stem + (format == ExportFormat.Mp4 ? "-moshed.mp4" : "-moshed.avi");
    }

    /// <summary>
    /// Lance un export de l'état courant, sous <see cref="Gate"/>. Il part de
    /// l'AVI moshé déjà rendu pour l'aperçu, refait seulement si l'état a
    /// changé depuis, au lieu d'un nouveau rendu en mémoire. L'AVI est copié
    /// tout de suite ; le MP4 s'encode ensuite en arrière-plan, depuis une
    /// copie : les éditions suivantes peuvent réécrire l'AVI moshé sans le
    /// toucher. Un export précédent est annulé, et son dossier supprimé.
    /// </summary>
    /// <param name="format">MP4 ou AVI.</param>
    /// <param name="savePath">Le fichier choisi par « Enregistrer sous » ; null pour un téléchargement.</param>
    /// <param name="ct">Annulation de la requête : elle n'arrête pas l'encodage, qui a son propre jeton.</param>
    /// <exception cref="InvalidOperationException">Toutes les frames sont supprimées : rien à exporter.</exception>
    public async Task<ExportJob> StartExportAsync(ExportFormat format, string? savePath, CancellationToken ct)
    {
        int frames = Output().Count;
        if (frames == 0) throw new InvalidOperationException("Rien à exporter : toutes les frames sont supprimées.");

        DiscardExport();
        await EnsureMoshedRenderAsync(CombinedHash(), ct);

        var job = new ExportJob(format, ExportName(FileName, format), Path.Combine(ExportsDirectory, Guid.NewGuid().ToString("N")[..12]), savePath);
        System.IO.Directory.CreateDirectory(job.Directory);
        Export = job;

        if (format == ExportFormat.Avi)
        {
            try
            {
                using var file = ExportFile.Create(job.OutputPath);
                File.Copy(MoshedAviPath, file.TempPath, overwrite: true);
                file.Commit();
                job.Complete(encoder: null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                job.Fail($"Enregistrement impossible : {ex.Message}");
            }
            return job;
        }

        string source = Path.Combine(job.Directory, "source.avi");
        File.Copy(MoshedAviPath, source);
        _ = Task.Run(() => EncodeMp4Async(job, source, frames));
        return job;
    }

    /// <summary>Annule l'export en cours s'il y en a un, et supprime ce qu'il a laissé à télécharger.</summary>
    public void DiscardExport()
    {
        if (Export is not { } job) return;
        Export = null;
        job.Cancel();
        MoshSessionStore.TryDelete(job.Directory);
    }

    private async Task EncodeMp4Async(ExportJob job, string source, int frames)
    {
        try
        {
            using var file = ExportFile.Create(job.OutputPath);
            string encoder = await FfmpegExport.ToMp4Async(_runner, source, file.TempPath, frames, Fps, job, job.Token);
            job.Token.ThrowIfCancellationRequested();
            file.Commit();
            job.Complete(encoder);
        }
        catch (OperationCanceledException)
        {
            job.Cancel();
        }
        catch (Exception ex)
        {
            job.Fail(ex is IOException or UnauthorizedAccessException ? $"Enregistrement impossible : {ex.Message}" : ex.Message);
        }
        finally
        {
            try
            {
                File.Delete(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // le dossier de l'export part de toute façon avec lui
            }
        }
    }

    private bool IsFrame(int frame) => frame >= 0 && frame < Frames.Count;

    /// <summary>Lâche les fichiers ouverts du buffer ; le dossier, lui, part avec le store.</summary>
    public void Dispose() => Buffer.Dispose();
}
