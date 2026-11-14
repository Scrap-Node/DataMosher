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
/// Les exports, comme dans l'application native : un dialogue de test répond
/// à « Enregistrer sous » (<c>save=true</c>). Sans <c>save</c>, l'export se
/// télécharge, comme sur le web. Le MP4 passe par le ffmpeg du PATH.
/// </summary>
public sealed class ExportTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly FakeDialog _dialog = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("datamosher-save-").FullName;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.AddDataMosher();
        builder.Services.AddSingleton<ISaveFileDialog>(_dialog);
        _app = builder.Build();
        _app.MapDataMosherApi();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    private MoshSessionStore Store => _app.Services.GetRequiredService<MoshSessionStore>();

    [Fact]
    public async Task Host_SaysTheNativeAppHasASaveDialog()
    {
        var host = await _client.GetFromJsonAsync<HostDto>("/api/host", Json);
        Assert.True(host!.SaveDialog);
    }

    // ---------- MP4 ----------

    [Fact]
    public async Task Mp4_EncodesInTheBackground_ThenDownloads()
    {
        string id = await ImportAsync();

        var job = (await StartAsync(id, "mp4")).Job!;
        Assert.Equal(ExportFormat.Mp4, job.Format);
        job = await WaitAsync(id, job.Id);

        Assert.Equal(ExportState.Done, job.State);
        Assert.Equal(1, job.Progress);
        Assert.Contains(job.Encoder, FfmpegExport.Mp4Encoders());
        var file = await _client.GetAsync($"/api/videos/{id}/exports/{job.Id}/file");
        Assert.Equal("video/mp4", file.Content.Headers.ContentType?.MediaType);
        Assert.Equal("essai-moshed.mp4", file.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal("ftyp", Encoding.ASCII.GetString((await file.Content.ReadAsByteArrayAsync()).AsSpan(4, 4)));
    }

    [Fact]
    public async Task Mp4_CancelledOnTheWeb_LeavesNothingToDownload()
    {
        string id = await ImportAsync();
        string exports = Path.Combine(Store.Root, id, "exports");

        var job = (await StartAsync(id, "mp4")).Job!;
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/videos/{id}/exports/{job.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/videos/{id}/exports/{job.Id}/file")).StatusCode);
        for (int i = 0; i < 50 && Directory.EnumerateFiles(exports, "*", SearchOption.AllDirectories).Any(); i++)
            await Task.Delay(100);
        Assert.Empty(Directory.EnumerateFiles(exports, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Mp4_IsSavedWhereTheUserChose_WithoutLeavingATemporary()
    {
        string id = await ImportAsync();
        _dialog.Answer = Path.Combine(_dir, "mon mosh");

        var job = (await StartAsync(id, "mp4", save: true)).Job!;
        job = await WaitAsync(id, job.Id);

        string expected = Path.Combine(_dir, "mon mosh.mp4");
        Assert.Equal(ExportState.Done, job.State);
        Assert.Equal(expected, job.Path);
        Assert.Equal("mon mosh.mp4", job.FileName);
        Assert.Equal("essai-moshed.mp4", _dialog.SuggestedName);
        Assert.Equal([expected], Directory.GetFiles(_dir));
        Assert.Equal("ftyp", Encoding.ASCII.GetString(File.ReadAllBytes(expected).AsSpan(4, 4)));
        // rien à télécharger : le fichier est déjà là où il doit être
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/videos/{id}/exports/{job.Id}/file")).StatusCode);
    }

    [Fact]
    public async Task Mp4_CancelledLeavesNothingBehind()
    {
        string id = await ImportAsync();
        _dialog.Answer = Path.Combine(_dir, "annule.mp4");

        var job = (await StartAsync(id, "mp4", save: true)).Job!;
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/videos/{id}/exports/{job.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/videos/{id}/exports/{job.Id}")).StatusCode);
        // le temps que ffmpeg soit arrêté et le temporaire supprimé
        for (int i = 0; i < 50 && Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).Length > 0; i++)
            await Task.Delay(100);
        Assert.Empty(Directory.GetFiles(_dir, "*", SearchOption.AllDirectories));
    }

    // ---------- AVI ----------

    [Fact]
    public async Task Avi_IsSavedRightAway_AsTheMoshedRender()
    {
        string id = await ImportAsync();
        await _client.PostAsync($"/api/videos/{id}/frames/10/delete", null);
        _dialog.Answer = Path.Combine(_dir, "brut");

        var job = (await StartAsync(id, "avi", save: true)).Job!;

        string expected = Path.Combine(_dir, "brut.avi");
        Assert.Equal(ExportState.Done, job.State);
        Assert.Equal(expected, job.Path);
        Assert.Equal(".avi", _dialog.Type?.Extension);
        var session = Store.Get(id)!;
        Assert.Equal(await AviRender.ToBytesAsync(session.Buffer, session.Script), File.ReadAllBytes(expected));
    }

    [Fact]
    public async Task SaveAs_CancelledStartsNothing()
    {
        string id = await ImportAsync();
        _dialog.Answer = null;

        var start = await StartAsync(id, "avi", save: true);

        Assert.Null(start.Job);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task SaveAs_SaysWhyTheFileCouldNotBeWritten()
    {
        string id = await ImportAsync();
        _dialog.Answer = Path.Combine(_dir, "dossier-absent", "brut.avi");

        var job = (await StartAsync(id, "avi", save: true)).Job!;

        Assert.Equal(ExportState.Failed, job.State);
        Assert.StartsWith("Enregistrement impossible", job.Error);
    }

    [Fact]
    public async Task ANewExportReplacesThePreviousOne()
    {
        string id = await ImportAsync();
        var first = (await StartAsync(id, "avi")).Job!;
        var second = (await StartAsync(id, "avi")).Job!;

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/videos/{id}/exports/{first.Id}/file")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/videos/{id}/exports/{second.Id}/file")).StatusCode);
    }

    // ---------- outils ----------

    private async Task<string> ImportAsync()
    {
        var content = new ByteArrayContent(ApiTests.Mp4.Value);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/videos?gop=10") { Content = content };
        request.Headers.Add("X-File-Name", "essai.mp4");
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MoshStateDto>(Json))!.Id;
    }

    private async Task<ExportStartDto> StartAsync(string id, string format, bool save = false)
    {
        var response = await _client.PostAsync($"/api/videos/{id}/exports?format={format}&save={(save ? "true" : "false")}", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ExportStartDto>(Json))!;
    }

    /// <summary>Interroge l'export jusqu'à ce qu'il ne tourne plus, comme le front.</summary>
    private async Task<ExportJobDto> WaitAsync(string id, string job)
    {
        for (int i = 0; i < 300; i++)
        {
            var dto = (await _client.GetFromJsonAsync<ExportJobDto>($"/api/videos/{id}/exports/{job}", Json))!;
            if (dto.State != ExportState.Running) return dto;
            await Task.Delay(100);
        }
        throw new TimeoutException("L'export tourne encore au bout de 30 s.");
    }

    private sealed class FakeDialog : ISaveFileDialog
    {
        public string? Answer { get; set; }
        public string? SuggestedName { get; private set; }
        public SaveFileType? Type { get; private set; }

        public Task<string?> AskAsync(string suggestedName, SaveFileType type, CancellationToken ct)
        {
            SuggestedName = suggestedName;
            Type = type;
            return Task.FromResult(Answer);
        }
    }
}
