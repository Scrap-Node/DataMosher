using DataGlitchCore.Core;
using DataMosher.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DataMosher.Server;

/// <summary>
/// L'API du front. Le montage, la destruction et tout ce qui passe par ffmpeg
/// restent ici, en .NET ; le front ne reçoit que l'état de la timeline et des
/// images à montrer.
/// </summary>
internal static class DataMosherApi
{
    private const long Mb = 1024L * 1024L;

    /// <summary>
    /// Taille maximale du fichier envoyé, fixe : le conteneur importé peut être
    /// bien plus petit que l'AVI issu de la conversion.
    /// </summary>
    internal const int MaxUploadMb = 300;

    internal const int DefaultGop = 12;

    /// <summary>Taille maximale du rendu moshé proposée par défaut, en Mo.</summary>
    internal const int DefaultMaxMb = 200;

    /// <summary>
    /// Plafond du rendu : les tailles d'un AVI sans OpenDML tiennent sur 32 bits,
    /// ramenées au multiple de 50 immédiatement inférieur pour tomber sur un cran
    /// du curseur. La vidéo, elle, reste sur disque : sa taille ne coûte plus de
    /// mémoire.
    /// </summary>
    internal const int MaxMbCeiling = 4050;

    public static void MapDataMosherApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/limits", () => new LimitsDto(DefaultMaxMb, MaxMbCeiling, MaxUploadMb, DefaultGop));
        api.MapGet("/host", ([FromServices] ISaveFileDialog? dialog) => new HostDto(dialog is not null));

        api.MapPost("/videos", ImportAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxUploadMb * Mb + 1024 * 1024));

        var video = api.MapGroup("/videos/{id}");
        video.MapGet("", (string id, MoshSessionStore store, CancellationToken ct) =>
            WithSessionAsync(id, store, ct, (s, _) => Task.FromResult(Results.Ok(State(s)))));
        video.MapDelete("", (string id, MoshSessionStore store) => store.Remove(id) ? Results.NoContent() : Gone());

        // aperçus
        video.MapGet("/frames/{frame:int}/original.jpg", OriginalImageAsync);
        video.MapGet("/frames/{frame:int}/moshed.jpg", MoshedImageAsync);

        // montage
        video.MapPost("/frames/{frame:int}/delete", (string id, int frame, MoshSessionStore store, CancellationToken ct) =>
            EditAsync(id, store, ct, s => s.ToggleDelete(frame)));
        video.MapPost("/frames/{frame:int}/duplicate", (string id, int frame, int? times, MoshSessionStore store, CancellationToken ct) =>
            EditAsync(id, store, ct, s => s.Duplicate(frame, times ?? 8)));
        video.MapPost("/frames/{frame:int}/clear", (string id, int frame, MoshSessionStore store, CancellationToken ct) =>
            EditAsync(id, store, ct, s => s.Clear(frame)));
        video.MapPost("/frames/{frame:int}/paste", PasteAsync);
        video.MapPost("/frames/{frame:int}/clear-pastes", (string id, int frame, MoshSessionStore store, CancellationToken ct) =>
            EditAsync(id, store, ct, s => s.ClearPastes(frame)));
        video.MapPost("/script/{step}", ScriptStepAsync);

        // destruction d'octets
        video.MapGet("/destruction/estimate", Estimate);
        video.MapPost("/destruction", DestroyAsync);
        video.MapPost("/destruction/{step}", JournalStepAsync);

        // lecture et export
        video.MapPost("/playback", PlaybackAsync);
        video.MapGet("/playback/{clip}/{kind}/{index:int}.jpg", PlaybackImage);
        video.MapPost("/exports", StartExportAsync);
        video.MapGet("/exports/{job}", ExportStatus);
        video.MapGet("/exports/{job}/file", ExportDownload);
        video.MapDelete("/exports/{job}", (string id, string job, MoshSessionStore store, CancellationToken ct) =>
            WithSessionAsync(id, store, ct, (s, _) =>
            {
                if (s.Export?.Id != job) return Task.FromResult(Results.NotFound());
                s.DiscardExport();
                return Task.FromResult(Results.NoContent());
            }));
    }

    // ---------- import ----------

    /// <summary>
    /// Corps = le fichier vidéo, copié dans le dossier de la vidéo ; il est
    /// converti en AVI MPEG-4 par ffmpeg, avec le GOP demandé, puis ouvert sur
    /// disque (spec du buffer de DataGlitchCore, §11). Seul un AVI OpenDML, au-delà
    /// d'1 Gio, est refusé, par AviIndex.
    /// </summary>
    private static async Task<IResult> ImportAsync(
        HttpRequest request, MoshSessionStore store, Ffmpeg ffmpeg, int? gop, int? maxMb, CancellationToken ct)
    {
        string name = Uri.UnescapeDataString(request.Headers["X-File-Name"].ToString());
        if (string.IsNullOrWhiteSpace(name)) name = "sans-titre.avi";
        int mb = Math.Clamp(maxMb ?? DefaultMaxMb, 1, MaxMbCeiling);
        int gopSize = Math.Clamp(gop ?? DefaultGop, 2, 60);

        FfmpegRunner runner;
        try
        {
            runner = ffmpeg.Runner;
        }
        catch (FileNotFoundException ex)
        {
            return Refused($"Import impossible : {ex.Message}");
        }

        var (id, dir) = store.Reserve();
        FileBuffer? buffer = null;
        try
        {
            string rawPath = Path.Combine(dir, "upload" + Path.GetExtension(name));
            await SourceFile.CopyAsync(request.Body, rawPath, MaxUploadMb * Mb + 1024 * 1024, ct);

            string aviPath = Path.Combine(dir, "source.avi");
            await FfmpegImport.ImportAsync(runner, rawPath, aviPath, new ImportOptions { GopSize = gopSize }, ct);
            File.Delete(rawPath);

            // la place se fait avant d'ouvrir, pas après
            store.MakeRoom();
            buffer = FileBuffer.Open(aviPath, dir);
            var frames = AviIndex.Parse(buffer);
            if (frames.Count == 0) throw new InvalidOperationException("aucune frame vidéo trouvée après import.");

            // la cadence, et la base de temps qui sert à se positionner sur une I-frame pour les aperçus
            var timing = AviIndex.ReadTiming(buffer);
            var session = store.Add(new MoshSession(
                id, dir, name, buffer, frames, aviPath, mb, timing.FramesPerSecond, runner, timeBase: timing.TimeBase));
            return Results.Created($"/api/videos/{id}", State(session));
        }
        catch (Exception ex)
        {
            buffer?.Dispose();
            MoshSessionStore.TryDelete(dir);
            if (ex is OperationCanceledException) throw;
            return Refused($"Import impossible : {ex.Message}");
        }
    }

    // ---------- état ----------

    private static MoshStateDto State(MoshSession s)
    {
        var plan = s.Script.EffectivePlan();
        var flags = new int[s.Frames.Count];
        var duplicates = new Dictionary<int, int>();
        foreach (var f in s.Frames)
        {
            int v = f.IsKeyframe ? 1 : 0;
            switch (plan.Units.GetValueOrDefault(f.Number))
            {
                case DeleteUnit:
                    v |= 2;
                    break;
                case RepeatUnit d:
                    v |= 4;
                    duplicates[f.Number] = d.Times;
                    break;
            }
            if (f.Number < s.Bent.Length && s.Bent[f.Number]) v |= 8;
            flags[f.Number] = v;
        }

        var isKeyframe = MoshSequence.IsKeyframe(s.Frames);
        var insertions = plan.Insertions
            .OrderBy(p => p.Key)
            .SelectMany(p => p.Value)
            .Select(i => new InsertionDto(i.After, i.First, i.Count, i.Times, i.SkipKeyUnits, i.SlotCount(isKeyframe)))
            .ToArray();

        return new MoshStateDto(
            s.Id,
            s.FileName,
            s.Truncated,
            s.MaxMb,
            s.Frames.Count,
            s.Frames.Count(f => f.IsKeyframe),
            s.Fps,
            s.Output().Count,
            flags,
            duplicates,
            insertions,
            s.CombinedHash(),
            new HistoryDto(s.Script.Applied.Count, s.Script.CanUndo, s.Script.CanRedo),
            new HistoryDto(s.Journal.History.Count, s.Journal.CanUndo, s.Journal.CanRedo, s.Journal.MergedPasses));
    }

    // ---------- aperçus ----------

    /// <summary>
    /// La frame source. Sans le verrou de la vidéo : la source ne change jamais,
    /// et son aperçu n'a pas à attendre un rendu moshé. Une vidéo fermée
    /// pendant l'extraction répond comme une vidéo inconnue.
    /// </summary>
    private static async Task<IResult> OriginalImageAsync(
        string id, int frame, HttpResponse response, MoshSessionStore store, CancellationToken ct)
    {
        if (store.Get(id) is not { } s) return Gone();
        if (frame < 0 || frame >= s.Frames.Count) return Results.NotFound();
        string? path;
        try
        {
            path = await s.OriginalImageAsync(frame, ct);
        }
        catch (OperationCanceledException) when (s.Closing.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Gone();
        }
        if (path is null || OpenImage(path) is not { } image) return Gone();
        // l'AVI source ne change jamais pendant la vie de la vidéo
        response.Headers.CacheControl = "private, max-age=31536000, immutable";
        return Results.Stream(image, "image/jpeg");
    }

    /// <summary>
    /// La frame dans le rendu moshé courant. <c>h</c> est le hash d'état que le
    /// front a reçu : s'il ne correspond plus, l'image demandée n'existe plus et
    /// le navigateur ne doit rien garder en cache sous cette adresse. <c>slot</c>
    /// choisit, parmi les frames qui jouent à cette position (copies d'une
    /// duplication, frames collées), celle à montrer.
    /// </summary>
    private static Task<IResult> MoshedImageAsync(
        string id, int frame, string? h, int? slot, HttpResponse response, MoshSessionStore store, CancellationToken ct) =>
        WithSessionAsync(id, store, ct, async (s, token) =>
        {
            if (frame < 0 || frame >= s.Frames.Count) return Results.NotFound();
            if (h is not null && h != s.CombinedHash())
                return Results.Problem(detail: "L'état a changé depuis : recharge l'aperçu.", statusCode: StatusCodes.Status409Conflict);
            string? path = await s.MoshedImageAsync(frame, slot ?? 0, token);
            if (path is null)
                return Results.Problem(detail: "Rien à montrer : le montage a supprimé toutes les frames.", statusCode: StatusCodes.Status404NotFound);
            if (OpenImage(path) is not { } image) return Results.NotFound();
            response.Headers.CacheControl = h is null ? "no-store" : "private, max-age=31536000, immutable";
            return Results.Stream(image, "image/jpeg");
        });

    // ---------- montage ----------

    private static Task<IResult> EditAsync(string id, MoshSessionStore store, CancellationToken ct, Func<MoshSession, bool> edit) =>
        WithSessionAsync(id, store, ct, (s, _) => Task.FromResult(Results.Ok(new ActionResult(edit(s), State(s)))));

    /// <summary>
    /// Colle les frames <c>[first, first + count)</c> après la frame
    /// <c>frame</c>. Un collage impossible (que des I-frames sans elles, cap
    /// RAM dépassé) est refusé avec sa raison, pas seulement « sans effet ».
    /// </summary>
    private static Task<IResult> PasteAsync(
        string id, int frame, int first, int count, int? times, bool? pFramesOnly, MoshSessionStore store, CancellationToken ct) =>
        WithSessionAsync(id, store, ct, (s, _) =>
        {
            try
            {
                bool changed = s.Paste(frame, first, count, times ?? 1, pFramesOnly ?? false);
                return Task.FromResult(Results.Ok(new ActionResult(changed, State(s))));
            }
            catch (InvalidOperationException ex)
            {
                return Task.FromResult(Refused(ex.Message));
            }
        });

    private static Task<IResult> ScriptStepAsync(string id, string step, MoshSessionStore store, CancellationToken ct) =>
        WithSessionAsync(id, store, ct, (s, _) =>
        {
            bool changed;
            switch (step)
            {
                case "undo":
                    changed = s.Script.CanUndo;
                    s.Script.Undo();
                    break;
                case "redo":
                    changed = s.Script.CanRedo;
                    s.Script.Redo();
                    break;
                case "reset":
                    changed = s.Script.CanUndo;
                    s.Script.ResetAll();
                    break;
                default:
                    return Task.FromResult(Results.NotFound());
            }
            return Task.FromResult(Results.Ok(new ActionResult(changed, State(s))));
        });

    // ---------- destruction d'octets ----------

    /// <summary>
    /// Ce qu'une passe toucherait. Sans le verrou de la vidéo : le masque ne
    /// dépend que des frames de l'import, qui ne changent jamais, et
    /// l'estimation n'a pas à attendre un rendu.
    /// </summary>
    private static IResult Estimate(
        string id, FrameScope scope, int frame, DestructionOperator op, int blockSize, MoshSessionStore store)
    {
        if (store.Get(id) is not { } s) return Gone();
        var mask = s.Mask(scope, frame);
        int block = MoshSession.EffectiveBlockSize(op, blockSize);
        long blocks = mask.Regions.Sum(r => (r.Length + block - 1) / block);
        return Results.Ok(new EstimateDto(mask.Regions.Count, mask.TotalBytes, blocks, block));
    }

    private static Task<IResult> DestroyAsync(string id, DestructionRequest req, MoshSessionStore store, CancellationToken ct) =>
        WithSessionAsync(id, store, ct, (s, _) =>
        {
            var options = new DestructionOptions
            {
                Operator = req.Operator,
                Density = Math.Clamp(req.Density, 0, 1),
                BlockSize = Math.Clamp(req.BlockSize, 1, 512),
                Seed = req.Seed,
                XorMask = (byte)Math.Clamp(req.XorMask, 0, 255),
                FixedValue = (byte)Math.Clamp(req.FixedValue, 0, 255),
                BitRotate = Math.Clamp(req.BitRotate, 1, 7),
                MaxShiftBlocks = Math.Clamp(req.MaxShiftBlocks, 1, 64),
            };
            try
            {
                var batch = s.Destroy(req.Scope, req.Frame, options);
                return Task.FromResult(Results.Ok(new ActionResult(batch is not null, State(s))));
            }
            catch (Exception ex) when (ex is DiskBudgetExceededException or IOException)
            {
                // hors budget, ou la fusion des passes les plus anciennes a échoué : rien n'a changé
                return Task.FromResult(Refused(ex.Message));
            }
        });

    private static Task<IResult> JournalStepAsync(string id, string step, MoshSessionStore store, CancellationToken ct) =>
        WithSessionAsync(id, store, ct, (s, _) =>
        {
            bool changed;
            switch (step)
            {
                case "undo":
                    changed = s.Journal.Undo() is not null;
                    break;
                case "redo":
                    changed = s.Journal.Redo() is not null;
                    break;
                case "reset":
                    // remet aussi les octets à l'original : un historique vide
                    // sur un buffer encore bendé mentirait
                    changed = s.Journal.CanUndo || s.Journal.MergedPasses > 0;
                    s.Journal.ResetAll();
                    break;
                default:
                    return Task.FromResult(Results.NotFound());
            }
            s.RecomputeBent();
            return Task.FromResult(Results.Ok(new ActionResult(changed, State(s))));
        });

    // ---------- lecture et export ----------

    private static Task<IResult> PlaybackAsync(string id, int frame, MoshSessionStore store, CancellationToken ct) =>
        WithSessionAsync(id, store, ct, async (s, token) =>
        {
            try
            {
                return Results.Ok(await s.PreparePlaybackAsync(Math.Clamp(frame, 0, s.Frames.Count - 1), token));
            }
            catch (InvalidOperationException ex)
            {
                return Refused(ex.Message);
            }
        });

    /// <summary>
    /// Une image d'un clip préparé. Pas de verrou : les fichiers d'un clip ne
    /// changent plus une fois extraits, leur nom porte l'état dont ils viennent.
    /// Un clip qui disparaît (vidéo fermée) répond 404, jamais une erreur.
    /// </summary>
    private static IResult PlaybackImage(string id, string clip, string kind, int index, HttpResponse response, MoshSessionStore store)
    {
        if (store.Get(id) is not { } s) return Gone();
        if (index < 0 || kind is not ("orig" or "mosh") || !IsSafeSegment(clip)) return Results.NotFound();
        if (OpenImage(Path.Combine(s.PlaybackDirectory(clip, kind), $"{index}.jpg")) is not { } image) return Results.NotFound();
        response.Headers.CacheControl = "private, max-age=31536000, immutable";
        return Results.Stream(image, "image/jpeg");
    }

    /// <summary>
    /// Une image ouverte tout de suite, pendant que l'opération qui l'a
    /// produite tient encore la vidéo : fermée ensuite, son dossier peut partir
    /// sans couper la réponse. Null si elle n'existe pas ou plus.
    /// </summary>
    private static FileStream? OpenImage(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lance un export. <c>format</c> : <c>mp4</c> ou <c>avi</c>. Avec
    /// <c>save=true</c>, dans l'application native, le serveur demande d'abord
    /// où enregistrer, hors du verrou pour ne pas bloquer la vidéo pendant que
    /// l'utilisateur choisit, puis écrit lui-même le fichier. Sinon, l'export
    /// se télécharge une fois fini, depuis <see cref="ExportDownload"/>.
    /// </summary>
    private static async Task<IResult> StartExportAsync(
        string id, string? format, bool? save, MoshSessionStore store, [FromServices] ISaveFileDialog? dialog, CancellationToken ct)
    {
        if (store.Get(id) is not { } s) return Gone();
        if (!TryParseExport(format, out var kind)) return UnknownExport(format);

        string? savePath = null;
        if (save == true)
        {
            if (dialog is null) return NoSaveDialog();
            var type = kind == ExportFormat.Mp4 ? new SaveFileType("Vidéo MP4", ".mp4") : new SaveFileType("Vidéo AVI", ".avi");
            string? chosen = await dialog.AskAsync(MoshSession.ExportName(s.FileName, kind), type, ct);
            if (chosen is null) return Results.Ok(new ExportStartDto(null));
            savePath = type.Complete(chosen);
        }

        return await WithSessionAsync(id, store, ct, async (session, token) =>
        {
            try
            {
                var job = await session.StartExportAsync(kind, savePath, token);
                return Results.Ok(new ExportStartDto(job.ToDto()));
            }
            catch (InvalidOperationException ex)
            {
                return Refused(ex.Message);
            }
        });
    }

    /// <summary>Où en est un export. Sans verrou : l'état d'un export se lit à tout moment, même pendant une édition.</summary>
    private static IResult ExportStatus(string id, string job, MoshSessionStore store)
    {
        if (store.Get(id) is not { } s) return Gone();
        return s.Export is { } export && export.Id == job ? Results.Ok(export.ToDto()) : ExportGone();
    }

    /// <summary>L'export fini, à télécharger par le navigateur, sous son nom.</summary>
    private static IResult ExportDownload(string id, string job, MoshSessionStore store)
    {
        if (store.Get(id) is not { } s) return Gone();
        if (s.Export is not { } export || export.Id != job || export.Saved || export.State != ExportState.Done
            || !File.Exists(export.OutputPath))
            return ExportGone();

        string type = export.Format == ExportFormat.Mp4 ? "video/mp4" : "video/x-msvideo";
        return Results.File(export.OutputPath, type, export.FileName);
    }

    private static bool TryParseExport(string? format, out ExportFormat kind)
    {
        switch (format)
        {
            case "mp4":
                kind = ExportFormat.Mp4;
                return true;
            case "avi":
                kind = ExportFormat.Avi;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    // ---------- outils ----------

    /// <summary>
    /// Exécute une opération sur une vidéo, sous son verrou ; 404 si elle n'est
    /// plus chargée. L'opération reçoit un jeton annulé avec la requête ou à la
    /// fermeture de la vidéo : fermée en cours de route, la vidéo répond 404,
    /// comme une vidéo inconnue, et son dossier attend que l'opération en soit
    /// sortie.
    /// </summary>
    private static async Task<IResult> WithSessionAsync(
        string id, MoshSessionStore store, CancellationToken ct, Func<MoshSession, CancellationToken, Task<IResult>> action)
    {
        if (store.Get(id) is not { } s) return Gone();
        using var lease = s.TryEnter();
        if (lease is null) return Gone();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Closing);
        try
        {
            await s.Gate.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (s.Closing.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Gone();
        }
        try
        {
            return await action(s, linked.Token);
        }
        catch (OperationCanceledException) when (s.Closing.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Gone();
        }
        finally
        {
            s.Gate.Release();
        }
    }

    /// <summary>
    /// Alphanumérique, tiret et souligné, borné en longueur : ni « .. » ni
    /// séparateur de chemin n'atteint jamais Path.Combine.
    /// </summary>
    private static bool IsSafeSegment(string s) =>
        s.Length is > 0 and <= 128 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static IResult Refused(string detail) =>
        Results.Problem(detail: detail, statusCode: StatusCodes.Status400BadRequest, title: "Action refusée");

    private static IResult UnknownExport(string? format) =>
        Results.Problem(
            detail: $"Format d'export inconnu : « {format} ». Formats possibles : mp4, avi.",
            statusCode: StatusCodes.Status400BadRequest,
            title: "Export refusé");

    private static IResult NoSaveDialog() =>
        Results.Problem(
            detail: "« Enregistrer sous » n'existe que dans l'application : la version web télécharge l'export.",
            statusCode: StatusCodes.Status404NotFound,
            title: "Indisponible");

    private static IResult ExportGone() =>
        Results.Problem(
            detail: "Cet export n'existe plus : relance-le.",
            statusCode: StatusCodes.Status404NotFound,
            title: "Export introuvable");

    private static IResult Gone() =>
        Results.Problem(
            detail: "Cette vidéo n'est plus chargée : réimporte-la.",
            statusCode: StatusCodes.Status404NotFound,
            title: "Vidéo introuvable");
}
