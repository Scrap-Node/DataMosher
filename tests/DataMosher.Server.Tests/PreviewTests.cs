using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataMosher.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DataMosher.Server.Tests;

/// <summary>
/// Les aperçus : ceux de la source sans le verrou de la vidéo et depuis l'I-frame
/// qui les précède, ceux du rendu moshé par lots, les extractions partagées, et
/// la fermeture d'une vidéo pendant une extraction. La vidéo est celle des
/// tests de l'API : 40 frames, GOP de 10.
/// </summary>
public sealed class PreviewTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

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

    // ---------- les octets ----------

    [Fact]
    public async Task AnOriginal_IsTheImageOfADecodeFromTheStart()
    {
        var (state, session) = await ImportAsync();
        Assert.Equal(new AviTimeBase(1, 25, 0), session.TimeBase);

        // la frame 17 se décode depuis l'I-frame 10
        var served = await _client.GetByteArrayAsync($"/api/videos/{state.Id}/frames/17/original.jpg");
        string expected = Path.Combine(Path.GetTempPath(), $"datamosher-orig-{Guid.NewGuid():N}.jpg");
        try
        {
            await FfmpegThumbnails.ExtractFrameByIndexAsync(FfmpegRunner.Resolve(Path.GetTempPath()), session.SourceAviPath, 17, expected);
            Assert.Equal(File.ReadAllBytes(expected), served);
        }
        finally
        {
            File.Delete(expected);
        }
    }

    [Fact]
    public async Task AMoshedPreview_BringsTheNextFramesWithIt()
    {
        var (state, session) = await ImportAsync();
        var deleted = await PostAsync<ActionResult>($"/api/videos/{state.Id}/frames/10/delete");
        var extractions = new ConcurrentQueue<string>();
        session.BeforeExtraction = (what, _) =>
        {
            extractions.Enqueue(what);
            return Task.CompletedTask;
        };

        string h = deleted.State.Hash;
        var first = await _client.GetByteArrayAsync($"/api/videos/{state.Id}/frames/12/moshed.jpg?h={h}");
        // les pas suivants sont déjà prêts : aucune extraction de plus
        for (int frame = 13; frame < 12 + MoshSession.MoshedPreviewBatch; frame++)
            await _client.GetByteArrayAsync($"/api/videos/{state.Id}/frames/{frame}/moshed.jpg?h={h}");
        Assert.Equal([$"moshé 11+{MoshSession.MoshedPreviewBatch}"], extractions);

        // et ce sont les images d'une extraction une à une
        string expected = Path.Combine(Path.GetTempPath(), $"datamosher-mosh-{Guid.NewGuid():N}.jpg");
        try
        {
            await FfmpegThumbnails.ExtractFrameByIndexAsync(
                FfmpegRunner.Resolve(Path.GetTempPath()), Path.Combine(session.Directory, "mosh.avi"), 11, expected);
            Assert.Equal(File.ReadAllBytes(expected), first);
        }
        finally
        {
            File.Delete(expected);
        }
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(session.Directory, "cache-mosh"), ".*"));
    }

    // ---------- sans le verrou ----------

    [Fact]
    public async Task OriginalsAndEstimates_DoNotWaitForTheVideoLock()
    {
        var (state, session) = await ImportAsync();
        // un rendu, une édition ou une lecture en cours tient le verrou
        await session.Gate.WaitAsync();
        try
        {
            var original = await _client.GetAsync($"/api/videos/{state.Id}/frames/23/original.jpg").WaitAsync(Patience);
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            Assert.Equal("image/jpeg", original.Content.Headers.ContentType?.MediaType);

            var estimate = await _client.GetAsync(
                $"/api/videos/{state.Id}/destruction/estimate?scope=All&frame=0&op=Xor&blockSize=64").WaitAsync(Patience);
            Assert.Equal(HttpStatusCode.OK, estimate.StatusCode);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    // ---------- extractions partagées ----------

    [Fact]
    public async Task TheSameOriginal_IsExtractedOnce_ForRequestsThatArriveTogether()
    {
        var (state, session) = await ImportAsync();
        var hold = Hold(session);

        var requests = Enumerable.Range(0, 3)
            .Select(_ => _client.GetByteArrayAsync($"/api/videos/{state.Id}/frames/15/original.jpg"))
            .ToList();
        await hold.Entered.Task.WaitAsync(Patience);
        await Task.Delay(200); // les deux autres demandes arrivent pendant l'extraction
        hold.Release.TrySetResult();

        var images = await Task.WhenAll(requests).WaitAsync(Patience);
        Assert.Equal(1, hold.Count);
        Assert.All(images, image => Assert.Equal(images[0], image));
    }

    [Fact]
    public async Task AnAbandonedRequest_LeavesTheExtractionToThoseStillWaiting()
    {
        var (state, session) = await ImportAsync();
        var hold = Hold(session);
        string url = $"/api/videos/{state.Id}/frames/25/original.jpg";

        using var abandon = new CancellationTokenSource();
        var abandoned = _client.GetAsync(url, abandon.Token);
        await hold.Entered.Task.WaitAsync(Patience);
        var waiting = _client.GetAsync(url);
        await Task.Delay(200);
        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        hold.Release.TrySetResult();
        var response = await waiting.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, hold.Count);
        Assert.False(hold.Cancelled.Task.IsCompleted);
    }

    [Fact]
    public async Task AnExtractionNobodyWaitsFor_Stops_AndLeavesNothingBehind()
    {
        var (state, session) = await ImportAsync();
        var hold = Hold(session);

        using var abandon = new CancellationTokenSource();
        var abandoned = _client.GetAsync($"/api/videos/{state.Id}/frames/31/original.jpg", abandon.Token);
        await hold.Entered.Task.WaitAsync(Patience);
        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        await hold.Cancelled.Task.WaitAsync(Patience);
        await WaitUntilAsync(() => !Directory.EnumerateFileSystemEntries(Path.Combine(session.Directory, "cache-orig")).Any());
    }

    // ---------- fermer une vidéo pendant une extraction ----------

    [Theory]
    [InlineData("original")]
    [InlineData("moshé")]
    public async Task ClosingDuringAnExtraction_Answers404_AndKeepsTheFolderUntilItHasLeft(string kind)
    {
        var (state, session) = await ImportAsync();
        var hold = Hold(session, recordFolder: true);
        string url = kind == "original"
            ? $"/api/videos/{state.Id}/frames/33/original.jpg"
            : $"/api/videos/{state.Id}/frames/33/moshed.jpg?h={state.Hash}";

        var request = _client.GetAsync(url);
        await hold.Entered.Task.WaitAsync(Patience);
        var removal = Task.Run(() => Store.Remove(state.Id));

        var response = await request.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("réimporte", await DetailAsync(response));
        Assert.True(await removal.WaitAsync(Patience));

        // l'extraction s'est arrêtée dans un dossier encore là ; il est parti ensuite
        Assert.True(await hold.FolderWhenCancelled.Task.WaitAsync(Patience));
        Assert.False(Directory.Exists(session.Directory));
    }

    /// <summary>
    /// La vidéo se ferme pendant que ffmpeg tourne, pas avant son lancement :
    /// ffmpeg est tué, l'extraction attend qu'il soit sorti avant de quitter
    /// la vidéo, la demande répond 404, et le dossier part ensuite.
    /// </summary>
    [Theory]
    [InlineData("original")]
    [InlineData("moshé")]
    public async Task ClosingWhileFfmpegRuns_Answers404_AndTheFolderLeavesAfterIt(string kind)
    {
        var (state, session) = await ImportAsync();
        var runner = _app.Services.GetRequiredService<Ffmpeg>().Runner;
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        // ffmpeg vient de démarrer : la vidéo se ferme à cet instant
        runner.Started = pid =>
        {
            if (started.TrySetResult(pid)) _ = session.CloseAsync();
        };
        try
        {
            string url = kind == "original"
                ? $"/api/videos/{state.Id}/frames/33/original.jpg"
                : $"/api/videos/{state.Id}/frames/33/moshed.jpg?h={state.Hash}";
            var response = await _client.GetAsync(url).WaitAsync(Patience);
            int pid = await started.Task.WaitAsync(Patience);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains("réimporte", await DetailAsync(response));
            Assert.True(Store.Remove(state.Id));
            Assert.False(IsRunning(pid), $"ffmpeg ({pid}) tourne encore");
            Assert.False(Directory.Exists(session.Directory));
        }
        finally
        {
            runner.Started = null;
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public async Task AClosedVideo_AnswersEveryPreview404()
    {
        var (state, session) = await ImportAsync();
        Assert.True(Store.Remove(state.Id));
        Assert.Null(session.TryEnter());
        Assert.Null(await session.OriginalImageAsync(3, CancellationToken.None));
        foreach (string url in new[] { "frames/3/original.jpg", $"frames/3/moshed.jpg?h={state.Hash}", "destruction/estimate?scope=All&frame=0&op=Xor&blockSize=64" })
            Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/videos/{state.Id}/{url}")).StatusCode);
    }

    // ---------- outils ----------

    /// <summary>Retient les extractions de la vidéo jusqu'à <see cref="Held.Release"/>, ou jusqu'à leur annulation.</summary>
    private static Held Hold(MoshSession session, bool recordFolder = false)
    {
        var held = new Held();
        session.BeforeExtraction = async (_, token) =>
        {
            Interlocked.Increment(ref held.Extractions);
            held.Entered.TrySetResult();
            try
            {
                await held.Release.Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                if (recordFolder) held.FolderWhenCancelled.TrySetResult(Directory.Exists(session.Directory));
                held.Cancelled.TrySetResult();
                throw;
            }
        };
        return held;
    }

    private sealed class Held
    {
        public int Extractions;
        public int Count => Volatile.Read(ref Extractions);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> FolderWhenCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition jamais atteinte");
            await Task.Delay(20);
        }
    }

    private async Task<(MoshStateDto State, MoshSession Session)> ImportAsync()
    {
        var content = new ByteArrayContent(ApiTests.Mp4.Value);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, string.Create(CultureInfo.InvariantCulture, $"/api/videos?gop=10&maxMb=200"))
        {
            Content = content,
        };
        request.Headers.Add("X-File-Name", "essai.mp4");
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var state = (await response.Content.ReadFromJsonAsync<MoshStateDto>(Json))!;
        return (state, Store.Get(state.Id)!);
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
