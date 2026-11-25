using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataMosher.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DataMosher.Server.Tests;

/// <summary>
/// L'API telle que le front l'appelle, sur un serveur de test en mémoire. La
/// vidéo est fabriquée par ffmpeg (mire de test, 40 frames, GOP de 10), comme
/// les fixtures des tests du moteur : ffmpeg doit être sur le PATH.
/// </summary>
public sealed class ApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    internal static readonly Lazy<byte[]> Mp4 = new(MakeMp4);

    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.AddDataMosher();
        _app = builder.Build();
        _app.MapDataMosherApi();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private MoshSessionStore Store => _app.Services.GetRequiredService<MoshSessionStore>();

    // ---------- import ----------

    [Fact]
    public async Task Import_ConvertsTheVideoAndDescribesItsFrames()
    {
        var state = await ImportAsync(gop: 10);

        Assert.Equal("essai.mp4", state.FileName);
        Assert.Equal(40, state.FrameCount);
        Assert.Equal(4, state.KeyframeCount);
        Assert.Equal(40, state.Frames.Length);
        Assert.Equal(1, state.Frames[0] & 1);
        Assert.Equal(1, state.Frames[10] & 1);
        Assert.Equal(0, state.Frames[5] & 1);
        Assert.Equal(40, state.OutputFrames);
        Assert.False(state.Script.CanUndo);
        Assert.True(Directory.Exists(Path.Combine(Store.Root, state.Id)));
    }

    [Fact]
    public async Task Import_RefusesWhatFfmpegCannotRead()
    {
        var response = await PostVideoAsync(Encoding.ASCII.GetBytes("pas une vidéo"), "note.mp4");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.StartsWith("Import impossible", await DetailAsync(response));
    }

    // ---------- montage ----------

    [Fact]
    public async Task DeletingAnIFrameShowsInTheStateAndIsUndoable()
    {
        var state = await ImportAsync(gop: 10);

        var deleted = await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/10/delete");
        Assert.True(deleted.Changed);
        Assert.Equal(2, deleted.State.Frames[10] & 2);
        Assert.Equal(39, deleted.State.OutputFrames);
        Assert.NotEqual(state.Hash, deleted.State.Hash);

        var undone = await PostAsync<ActionResult>($"/api/videos/{state.Id}/script/undo");
        Assert.True(undone.Changed);
        Assert.Equal(0, undone.State.Frames[10] & 2);
        Assert.True(undone.State.Script.CanRedo);

        var redone = await PostAsync<ActionResult>($"/api/videos/{state.Id}/script/redo");
        Assert.Equal(2, redone.State.Frames[10] & 2);

        var reset = await PostAsync<ActionResult>($"/api/videos/{state.Id}/script/reset");
        Assert.Equal(0, reset.State.Script.Count);
        Assert.Equal(40, reset.State.OutputFrames);
    }

    /// <summary>
    /// La clé de l'état suit ce que le montage produit, pas l'historique qui y
    /// mène : défaire une édition à la main retrouve la clé, donc le rendu et
    /// les aperçus déjà faits.
    /// </summary>
    [Fact]
    public async Task UndoingAnEditByHand_FindsTheSameStateKey()
    {
        var state = await ImportAsync(gop: 10);
        string video = $"/api/videos/{state.Id}";
        var before = await _client.GetByteArrayAsync($"{video}/frames/12/moshed.jpg?h={state.Hash}");

        var deleted = await PostAsync<ActionResult>($"{video}/frames/10/delete");
        Assert.NotEqual(state.Hash, deleted.State.Hash);
        var restored = await PostAsync<ActionResult>($"{video}/frames/10/delete");
        Assert.Equal(0, restored.State.Frames[10] & 2);
        Assert.Equal(2, restored.State.Script.Count);
        Assert.Equal(state.Hash, restored.State.Hash);
        Assert.Equal(before, await _client.GetByteArrayAsync($"{video}/frames/12/moshed.jpg?h={restored.State.Hash}"));

        await PostAsync<ActionResult>($"{video}/frames/5/duplicate?times=4");
        Assert.Equal(state.Hash, (await PostAsync<ActionResult>($"{video}/frames/5/clear")).State.Hash);
        await PostAsync<ActionResult>($"{video}/frames/20/paste?first=12&count=3");
        Assert.Equal(state.Hash, (await PostAsync<ActionResult>($"{video}/frames/20/clear-pastes")).State.Hash);

        // le même montage, atteint autrement, a la même clé ; un autre montage, une autre
        Assert.Equal(deleted.State.Hash, (await PostAsync<ActionResult>($"{video}/frames/10/delete")).State.Hash);
        Assert.NotEqual(deleted.State.Hash, (await PostAsync<ActionResult>($"{video}/frames/20/delete")).State.Hash);
    }

    /// <summary>
    /// Deux montages qui produisent des sorties différentes ont des clés
    /// différentes, même quand ils ne diffèrent que par le nombre de copies,
    /// par les I-frames laissées de côté au collage, ou par l'ordre de deux
    /// collages au même endroit : une clé qui en oublierait un servirait le
    /// rendu d'un autre montage.
    /// </summary>
    [Fact]
    public async Task TheStateKey_TellsApartMontagesThatPlayDifferently()
    {
        var state = await ImportAsync(gop: 10);
        string video = $"/api/videos/{state.Id}";

        async Task<(string Hash, int[] Mapped)> MontageAsync(params string[] edits)
        {
            await PostAsync<ActionResult>($"{video}/script/reset");
            MoshStateDto last = state;
            foreach (string edit in edits) last = (await PostAsync<ActionResult>($"{video}/{edit}")).State;
            var clip = await PostAsync<PlaybackDto>($"{video}/playback?frame=0");
            return (last.Hash, clip.Mapped);
        }

        var pairs = new (string What, string[] A, string[] B)[]
        {
            ("le nombre de copies", ["frames/5/duplicate?times=4"], ["frames/5/duplicate?times=5"]),
            ("le nombre de collages", ["frames/20/paste?first=12&count=3&times=1"], ["frames/20/paste?first=12&count=3&times=2"]),
            ("les I-frames laissées de côté", ["frames/20/paste?first=8&count=5"], ["frames/20/paste?first=8&count=5&pFramesOnly=true"]),
            ("l'ordre de deux collages", ["frames/20/paste?first=12&count=2", "frames/20/paste?first=30&count=2"],
                ["frames/20/paste?first=30&count=2", "frames/20/paste?first=12&count=2"]),
        };
        foreach (var (what, a, b) in pairs)
        {
            var first = await MontageAsync(a);
            var second = await MontageAsync(b);
            Assert.NotEqual(first.Mapped, second.Mapped); // deux sorties différentes…
            Assert.True(first.Hash != second.Hash, $"{what} : même clé pour deux sorties différentes"); // …deux clés
        }
    }

    [Fact]
    public async Task OnlyIFramesCanBeDeleted_AndOnlyPFramesDuplicated()
    {
        var state = await ImportAsync(gop: 10);

        Assert.False((await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/5/delete")).Changed);
        Assert.False((await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/10/duplicate?times=4")).Changed);

        var duplicated = await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/5/duplicate?times=4");
        Assert.True(duplicated.Changed);
        Assert.Equal(4, duplicated.State.Frames[5] & 4);
        Assert.Equal(4, duplicated.State.Duplicates[5]);
        Assert.Equal(43, duplicated.State.OutputFrames);

        var cleared = await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/5/clear");
        Assert.True(cleared.Changed);
        Assert.Empty(cleared.State.Duplicates);
    }

    [Fact]
    public async Task PastingFrames_InsertsThemAfterAFrame_InTheSameHistory()
    {
        var state = await ImportAsync(gop: 10);
        string video = $"/api/videos/{state.Id}";

        var pasted = await PostAsync<ActionResult>($"{video}/frames/20/paste?first=12&count=5&times=2");
        Assert.True(pasted.Changed);
        Assert.Equal(50, pasted.State.OutputFrames);
        Assert.Equal(new InsertionDto(20, 12, 5, 2, false, 10), Assert.Single(pasted.State.Insertions));
        Assert.NotEqual(state.Hash, pasted.State.Hash);

        // sans les I-frames : 8 à 12, moins l'I-frame 10, à la suite du premier collage
        var motionOnly = await PostAsync<ActionResult>($"{video}/frames/20/paste?first=8&count=5&pFramesOnly=true");
        Assert.Equal(54, motionOnly.State.OutputFrames);
        Assert.Equal([10, 4], motionOnly.State.Insertions.Select(i => i.Total));

        var undone = await PostAsync<ActionResult>($"{video}/script/undo");
        Assert.True(undone.Changed);
        Assert.Equal(50, undone.State.OutputFrames);

        var cleared = await PostAsync<ActionResult>($"{video}/frames/20/clear-pastes");
        Assert.True(cleared.Changed);
        Assert.Empty(cleared.State.Insertions);
        Assert.Equal(40, cleared.State.OutputFrames);
        Assert.False((await PostAsync<ActionResult>($"{video}/frames/20/clear-pastes")).Changed);
    }

    [Fact]
    public async Task Paste_RefusesWhatItCannotDo_AndSaysWhy()
    {
        var state = await ImportAsync(gop: 10, maxMb: 1);
        string video = $"/api/videos/{state.Id}";

        Assert.False((await PostAsync<ActionResult>($"{video}/frames/5/paste?first=38&count=5")).Changed);

        var onlyKeyframes = await _client.PostAsync($"{video}/frames/5/paste?first=10&count=1&pFramesOnly=true", null);
        Assert.Equal(HttpStatusCode.BadRequest, onlyKeyframes.StatusCode);
        Assert.StartsWith("Rien à coller", await DetailAsync(onlyKeyframes));

        var tooBig = await _client.PostAsync($"{video}/frames/5/paste?first=0&count=40&times=40", null);
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);
        Assert.Contains("taille maximale", await DetailAsync(tooBig));

        var after = await _client.GetFromJsonAsync<MoshStateDto>(video, Json);
        Assert.Equal(0, after!.Script.Count);
    }

    // ---------- destruction ----------

    [Fact]
    public async Task Estimate_SaysWhatAPassWouldTouch()
    {
        var state = await ImportAsync(gop: 10);
        var all = await _client.GetFromJsonAsync<EstimateDto>(
            $"/api/videos/{state.Id}/destruction/estimate?scope=All&frame=0&op=Xor&blockSize=64", Json);
        var keys = await _client.GetFromJsonAsync<EstimateDto>(
            $"/api/videos/{state.Id}/destruction/estimate?scope=KeyframesOnly&frame=0&op=Xor&blockSize=64", Json);
        var one = await _client.GetFromJsonAsync<EstimateDto>(
            $"/api/videos/{state.Id}/destruction/estimate?scope=CurrentFrame&frame=3&op=Xor&blockSize=64", Json);

        Assert.Equal(40, all!.Regions);
        Assert.Equal(4, keys!.Regions);
        Assert.Equal(1, one!.Regions);
        Assert.True(all.Bytes > keys.Bytes);
        Assert.Equal(64, all.EffectiveBlockSize);

        // la répétition de motif relève la taille de bloc à son minimum utile
        var repeat = await _client.GetFromJsonAsync<EstimateDto>(
            $"/api/videos/{state.Id}/destruction/estimate?scope=All&frame=0&op=DuplicateBlock&blockSize=1", Json);
        Assert.True(repeat!.EffectiveBlockSize > 1);
    }

    [Fact]
    public async Task Destruction_MarksTheTouchedFrames_AndItsJournalUndoes()
    {
        var state = await ImportAsync(gop: 10);
        var request = new DestructionRequest(
            FrameScope.CurrentFrame, 3, DataGlitchCore.Core.DestructionOperator.Xor, 1.0, 16, 0xFF, 0xFF, 1, 8, 42);

        var response = await _client.PostAsJsonAsync($"/api/videos/{state.Id}/destruction", request, Json);
        var destroyed = (await response.Content.ReadFromJsonAsync<ActionResult>(Json))!;
        Assert.True(destroyed.Changed);
        Assert.Equal(8, destroyed.State.Frames[3] & 8);
        Assert.Equal(0, destroyed.State.Frames[4] & 8);
        Assert.Equal(1, destroyed.State.Journal.Count);

        var undone = await PostAsync<ActionResult>($"/api/videos/{state.Id}/destruction/undo");
        Assert.True(undone.Changed);
        Assert.Equal(0, undone.State.Frames[3] & 8);
        Assert.Equal(state.Hash, undone.State.Hash);

        var reset = await PostAsync<ActionResult>($"/api/videos/{state.Id}/destruction/reset");
        Assert.False(reset.State.Journal.CanRedo);
    }

    /// <summary>
    /// Une passe s'applique au journal seule : le cœur (0.7.1) refuse une
    /// écriture concurrente d'une autre. Les passes demandées en même temps
    /// passent une à une par le verrou de la vidéo, et s'appliquent toutes.
    /// </summary>
    [Fact]
    public async Task PassesRequestedTogether_AreAllApplied_OneAtATime()
    {
        var state = await ImportAsync(gop: 10);
        var requests = Enumerable.Range(1, 6).Select(seed => _client.PostAsJsonAsync(
            $"/api/videos/{state.Id}/destruction",
            new DestructionRequest(FrameScope.All, 0, DataGlitchCore.Core.DestructionOperator.Xor, 0.2, 16, 0xFF, 0xFF, 1, 8, seed),
            Json)).ToList();
        foreach (var response in await Task.WhenAll(requests))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True((await response.Content.ReadFromJsonAsync<ActionResult>(Json))!.Changed);
        }
        var after = await _client.GetFromJsonAsync<MoshStateDto>($"/api/videos/{state.Id}", Json);
        Assert.Equal(6, after!.Journal.Count);
    }

    /// <summary>
    /// Revenir à l'original supprime les fichiers des passes en tâche de fond
    /// (cœur 0.7.1). Fermer la vidéo juste après attend ces suppressions avant
    /// de supprimer son dossier, et à l'arrêt, tout le dossier de travail part.
    /// </summary>
    [Fact]
    public async Task ClosingRightAfterAReset_LeavesNothingBehind()
    {
        foreach (bool shutdown in new[] { false, true })
        {
            var state = await ImportAsync(gop: 10);
            string video = $"/api/videos/{state.Id}";
            for (int seed = 1; seed <= 23; seed++)
            {
                var request = new DestructionRequest(FrameScope.All, 0, DataGlitchCore.Core.DestructionOperator.Xor, 0.3, 8, 0xFF, 0xFF, 1, 8, seed);
                (await _client.PostAsJsonAsync($"{video}/destruction", request, Json)).EnsureSuccessStatusCode();
            }
            Assert.True((await PostAsync<ActionResult>($"{video}/destruction/reset")).Changed);

            string dir = Path.Combine(Store.Root, state.Id);
            if (shutdown)
            {
                Store.Dispose();
                Assert.False(Directory.Exists(Store.Root));
            }
            else
            {
                Assert.True(Store.Remove(state.Id));
                Assert.False(Directory.Exists(dir));
            }
        }
    }

    /// <summary>
    /// La séquence de l'app native (DataMosher.Desktop) : démarrer l'hôte,
    /// importer, puis l'arrêter quand la fenêtre se ferme. Arrêté seulement,
    /// l'hôte laisse le dossier de travail ; disposé ensuite, il dispose le
    /// store, qui le supprime.
    /// </summary>
    [Fact]
    public async Task StoppingThenDisposingTheHost_RemovesTheWorkingFolder()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.AddDataMosher();
        var app = builder.Build();
        app.MapDataMosherApi();
        await app.StartAsync();
        var client = app.GetTestClient();
        var content = new ByteArrayContent(Mp4.Value);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/videos") { Content = content };
        request.Headers.Add("X-File-Name", "essai.mp4");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
        string root = app.Services.GetRequiredService<MoshSessionStore>().Root;

        await app.StopAsync();
        Assert.True(Directory.Exists(root));
        await app.DisposeAsync();
        Assert.False(Directory.Exists(root));
    }

    /// <summary>
    /// Au-delà de 20 passes, les plus anciennes fusionnent dans la base du
    /// journal : elles ne s'annulent plus une à une, mais restent appliquées.
    /// L'état le dit (<c>Merged</c>), pour que le front garde « Tout annuler »
    /// et la pastille « modifié », et numérote les passes jusqu'au bout.
    /// </summary>
    [Fact]
    public async Task Destruction_BeyondTwentyPasses_SaysWhatStaysMerged_UntilTheReset()
    {
        var state = await ImportAsync(gop: 10);
        string video = $"/api/videos/{state.Id}";

        MoshStateDto last = state;
        for (int frame = 1; frame <= 22; frame++)
        {
            var request = new DestructionRequest(
                FrameScope.CurrentFrame, frame, DataGlitchCore.Core.DestructionOperator.Xor, 1.0, 16, 0xFF, 0xFF, 1, 8, frame);
            var response = await _client.PostAsJsonAsync($"{video}/destruction", request, Json);
            var result = (await response.Content.ReadFromJsonAsync<ActionResult>(Json))!;
            Assert.True(result.Changed, $"passe sur la frame {frame}");
            last = result.State;
        }
        Assert.Equal(new HistoryDto(20, true, false, 2), last.Journal);
        Assert.Equal(0, last.Script.Merged);

        for (int i = 0; i < 20; i++) last = (await PostAsync<ActionResult>($"{video}/destruction/undo")).State;
        // plus rien d'annulable, mais les deux passes fusionnées restent appliquées
        Assert.Equal(new HistoryDto(0, false, true, 2), last.Journal);
        Assert.Equal([1, 2], Bent(last));
        Assert.NotEqual(state.Hash, last.Hash);

        var reset = await PostAsync<ActionResult>($"{video}/destruction/reset");
        Assert.True(reset.Changed);
        Assert.Equal(new HistoryDto(0, false, false, 0), reset.State.Journal);
        Assert.Empty(Bent(reset.State));
        Assert.Equal(state.Hash, reset.State.Hash);
    }

    private static int[] Bent(MoshStateDto state) =>
        state.Frames.Select((flags, i) => (flags, i)).Where(x => (x.flags & 8) != 0).Select(x => x.i).ToArray();

    // ---------- aperçus, lecture, export ----------

    [Fact]
    public async Task Previews_AreJpegs_AndAStaleStateIsRefused()
    {
        var state = await ImportAsync(gop: 10);

        var original = await _client.GetAsync($"/api/videos/{state.Id}/frames/12/original.jpg");
        Assert.Equal("image/jpeg", original.Content.Headers.ContentType?.MediaType);
        var moshed = await _client.GetAsync($"/api/videos/{state.Id}/frames/12/moshed.jpg?h={state.Hash}");
        Assert.Equal("image/jpeg", moshed.Content.Headers.ContentType?.MediaType);

        var deleted = await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/10/delete");
        var stale = await _client.GetAsync($"/api/videos/{state.Id}/frames/12/moshed.jpg?h={state.Hash}");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // une I-frame supprimée montre la frame qui joue à sa place : celle qui porte la bavure
        var smear = await _client.GetAsync($"/api/videos/{state.Id}/frames/10/moshed.jpg?h={deleted.State.Hash}");
        Assert.Equal("image/jpeg", smear.Content.Headers.ContentType?.MediaType);
        var next = await _client.GetAsync($"/api/videos/{state.Id}/frames/11/moshed.jpg?h={deleted.State.Hash}");
        Assert.Equal(await next.Content.ReadAsByteArrayAsync(), await smear.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Playback_PreparesBothSequences()
    {
        var state = await ImportAsync(gop: 10);
        await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/10/delete");

        var clip = await PostAsync<PlaybackDto>($"/api/videos/{state.Id}/playback?frame=0");
        Assert.Equal(0, clip.Start);
        Assert.Equal(39, clip.End);
        Assert.DoesNotContain(10, clip.Mapped);
        Assert.Equal(25, clip.Fps, 0);

        var mosh = await _client.GetAsync($"/api/videos/{state.Id}/playback/{clip.MoshClip}/mosh/0.jpg");
        Assert.Equal("image/jpeg", mosh.Content.Headers.ContentType?.MediaType);
        var orig = await _client.GetAsync($"/api/videos/{state.Id}/playback/{clip.OrigClip}/orig/{clip.Mapped[^1]}.jpg");
        Assert.Equal("image/jpeg", orig.Content.Headers.ContentType?.MediaType);

        // un nom de clip qui sortirait du dossier n'atteint jamais le disque
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/videos/{state.Id}/playback/..%2F..%2Fx/mosh/0.jpg")).StatusCode);
    }

    [Fact]
    public async Task PastedFrames_HaveTheirOwnPreview_AndPlayAfterTheirPastePoint()
    {
        var state = await ImportAsync(gop: 10);
        string video = $"/api/videos/{state.Id}";
        var pasted = await PostAsync<ActionResult>($"{video}/frames/20/paste?first=12&count=3");
        string h = pasted.State.Hash;

        // rang 0 : l'I-frame 20 elle-même ; rang 1 : la P-frame 12, décodée sur l'I-frame 20
        var own = await _client.GetByteArrayAsync($"{video}/frames/20/moshed.jpg?h={h}");
        var firstPasted = await _client.GetByteArrayAsync($"{video}/frames/20/moshed.jpg?h={h}&slot=1");
        var outOfRange = await _client.GetByteArrayAsync($"{video}/frames/20/moshed.jpg?h={h}&slot=9");
        Assert.NotEqual(own, firstPasted);
        Assert.Equal(own, outOfRange);

        // la tête de lecture reste sur la frame 20 pendant le collage
        var clip = await PostAsync<PlaybackDto>($"{video}/playback?frame=0");
        Assert.Equal(43, clip.End);
        Assert.Equal([20, 12, 13, 14, 21], clip.Mapped[20..25]);
        Assert.Equal([20, 20, 20, 20, 21], clip.Positions[20..25]);
        Assert.Equal([0, 1, 2, 3, 0], clip.Slots[20..25]);
    }

    [Fact]
    public async Task Export_DownloadsTheMoshedAviUnderItsName()
    {
        var state = await ImportAsync(gop: 10);
        await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/10/delete");

        var start = await PostAsync<ExportStartDto>($"/api/videos/{state.Id}/exports?format=avi");
        Assert.Equal(ExportState.Done, start.Job!.State);
        Assert.Null(start.Job.Path);

        var export = await _client.GetAsync($"/api/videos/{state.Id}/exports/{start.Job.Id}/file");
        Assert.Equal("essai-moshed.avi", export.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        var session = Store.Get(state.Id)!;
        Assert.Equal(await AviRender.ToBytesAsync(session.Buffer, session.Script), await export.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Export_RefusesAnUnknownFormat()
    {
        var state = await ImportAsync(gop: 10);
        var response = await _client.PostAsync($"/api/videos/{state.Id}/exports?format=gif", null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("mp4, avi", await DetailAsync(response));
    }

    [Fact]
    public async Task Host_HasNoSaveDialogOnTheWeb()
    {
        var host = await _client.GetFromJsonAsync<HostDto>("/api/host", Json);
        Assert.False(host!.SaveDialog);
    }

    [Fact]
    public async Task SaveAs_IsUnavailableOnTheWeb()
    {
        var state = await ImportAsync(gop: 10);
        var response = await _client.PostAsync($"/api/videos/{state.Id}/exports?format=avi&save=true", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("application", await DetailAsync(response));
    }

    [Fact]
    public async Task Delete_ForgetsTheVideoAndItsFolder()
    {
        var state = await ImportAsync(gop: 10);
        string dir = Path.Combine(Store.Root, state.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/videos/{state.Id}")).StatusCode);
        Assert.False(Directory.Exists(dir));

        var gone = await _client.GetAsync($"/api/videos/{state.Id}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Contains("réimporte", await DetailAsync(gone));
    }

    // ---------- outils ----------

    /// <summary>Mire de test en MP4 : 40 frames à 25 im/s, 160×120, encodeur mpeg4 natif.</summary>
    private static byte[] MakeMp4()
    {
        var runner = FfmpegRunner.Resolve(Path.GetTempPath());
        string path = Path.Combine(Path.GetTempPath(), $"datamosher-test-{Guid.NewGuid():N}.mp4");
        try
        {
            var result = runner.RunFfmpegAsync(
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc=duration=1.6:size=160x120:rate=25",
                "-c:v", "mpeg4", path,
            ]).GetAwaiter().GetResult();
            Assert.True(result.Success, result.StandardError);
            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private async Task<MoshStateDto> ImportAsync(int gop, int maxMb = 200)
    {
        var response = await PostVideoAsync(Mp4.Value, "essai.mp4", maxMb, gop);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MoshStateDto>(Json))!;
    }

    private Task<HttpResponseMessage> PostVideoAsync(byte[] body, string name, int maxMb = 200, int gop = 12)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, string.Create(CultureInfo.InvariantCulture, $"/api/videos?gop={gop}&maxMb={maxMb}"))
        {
            Content = content,
        };
        request.Headers.Add("X-File-Name", Uri.EscapeDataString(name));
        return _client.SendAsync(request);
    }

    private async Task<T> PostAsync<T>(string url)
    {
        var response = await _client.PostAsync(url, null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static async Task<string> DetailAsync(HttpResponseMessage response)
    {
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return problem.RootElement.GetProperty("detail").GetString() ?? "";
    }
}
