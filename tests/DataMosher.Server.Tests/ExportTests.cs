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
/// Les exports, suivis comme le front les suit : lancés, interrogés jusqu'au
/// bout, puis téléchargés. Le MP4 passe par le ffmpeg du PATH.
/// </summary>
public sealed class ExportTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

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

    private async Task<ExportStartDto> StartAsync(string id, string format)
    {
        var response = await _client.PostAsync($"/api/videos/{id}/exports?format={format}", null);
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
}
