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

    private readonly string _sessionDir =
        Path.Combine(Path.GetTempPath(), "DataMosher", Guid.NewGuid().ToString("N"));

    private FfmpegRunner? _runner;
    private FileBuffer? _buffer;
    private IReadOnlyList<VideoFrame>? _frames;
    private MoshScript _script = new();
    private string? _sourceAviPath;
    private string? _fileName;
    private FrameCache? _origCache;
    private FrameCache? _moshCache;

    private int _currentFrame;
    private ViewWindow _view = ViewWindow.Full;
    private bool _redraw;

    private bool _importing;
    private bool _previewBusy;
    private string? _error;
    private DotNetObjectReference<Home>? _selfRef;

    private int _importGop = 12;
    private int _duplicateTimes = 8;

    // ---------- repli des modules ----------

    private enum Sec { Fichier, Selection }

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
        try
        {
            _runner ??= FfmpegRunner.Resolve(AppContext.BaseDirectory);
            Directory.CreateDirectory(_sessionDir);

            var file = e.File;
            string rawPath = Path.Combine(_sessionDir, "upload" + Path.GetExtension(file.Name));
            await using (var fs = File.Create(rawPath))
            await using (var stream = file.OpenReadStream(MaxUploadBytes))
            {
                await stream.CopyToAsync(fs);
            }

            string aviPath = Path.Combine(_sessionDir, "source.avi");
            await FfmpegImport.ImportAsync(_runner, rawPath, aviPath, new ImportOptions { GopSize = _importGop });
            File.Delete(rawPath);

            var buffer = FileBuffer.Load(aviPath);
            var frames = AviIndex.Parse(buffer);
            if (frames.Count == 0)
                throw new InvalidOperationException("Aucune frame vidéo trouvée après import.");

            _buffer = buffer;
            _frames = frames;
            _sourceAviPath = aviPath;
            _fileName = file.Name;
            _script = new MoshScript();
            _currentFrame = 0;
            _view = ViewWindow.Full;
            _origCache = new FrameCache(Path.Combine(_sessionDir, "cache-orig"));
            _moshCache = new FrameCache(Path.Combine(_sessionDir, "cache-mosh"));

            await JS.InvokeVoidAsync("dataGlitch.reset");
            _redraw = true;
            await RefreshPreviewImagesAsync();
        }
        catch (Exception ex)
        {
            _error = $"Import impossible : {ex.Message}";
            _buffer = null;
            _frames = null;
        }
        finally
        {
            _importing = false;
            StateHasChanged();
        }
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

    // ---------- aperçu avant/après ----------

    private async Task RefreshPreviewImagesAsync()
    {
        if (_buffer is null || _frames is null || _runner is null ||
            _origCache is null || _moshCache is null || _sourceAviPath is null)
        {
            return;
        }

        _previewBusy = true;
        StateHasChanged();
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
            int outputIndex = FindOutputIndex(mapped, _currentFrame);
            if (outputIndex < 0)
            {
                await JS.InvokeVoidAsync("dataGlitch.clearImage", "mosh");
            }
            else
            {
                string hash = _script.ComputeHash();
                string moshKey = $"{hash}-{outputIndex}";
                if (!_moshCache.TryGet(moshKey, out string moshImgPath))
                {
                    moshImgPath = _moshCache.Reserve(moshKey);
                    string moshedAviPath = Path.Combine(_sessionDir, $"mosh-{hash}.avi");
                    if (!File.Exists(moshedAviPath))
                    {
                        var bytes = AviWriter.Render(_buffer, _script);
                        await File.WriteAllBytesAsync(moshedAviPath, bytes);
                    }
                    await FfmpegThumbnails.ExtractFrameByIndexAsync(_runner, moshedAviPath, outputIndex, moshImgPath);
                }
                await SendImageAsync("mosh", moshImgPath);
            }
            _error = null;
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _previewBusy = false;
            StateHasChanged();
        }
    }

    private async Task SendImageAsync(string kind, string jpegPath)
    {
        var bytes = await File.ReadAllBytesAsync(jpegPath);
        using var streamRef = new DotNetStreamReference(new MemoryStream(bytes));
        await JS.InvokeVoidAsync("dataGlitch.setImage", kind, streamRef);
    }

    /// <summary>Position, dans la séquence de SORTIE, de la copie de
    /// <paramref name="frameNumber"/> — ou, si cette frame a été supprimée,
    /// de la frame d'origine encore présente la plus proche en remontant
    /// dans le temps (ce qui serait réellement visible à cet instant dans
    /// la vidéo éditée).</summary>
    private static int FindOutputIndex(IReadOnlyList<int> mapped, int frameNumber)
    {
        for (int i = 0; i < mapped.Count; i++)
            if (mapped[i] == frameNumber) return i;

        for (int candidate = frameNumber - 1; candidate >= 0; candidate--)
            for (int i = 0; i < mapped.Count; i++)
                if (mapped[i] == candidate) return i;

        return mapped.Count > 0 ? 0 : -1;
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
            return new { n = f.Number, isKeyframe = f.IsKeyframe, edit };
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
        try
        {
            if (Directory.Exists(_sessionDir)) Directory.Delete(_sessionDir, recursive: true);
        }
        catch (IOException) { /* nettoyage best-effort */ }
        catch (UnauthorizedAccessException) { /* nettoyage best-effort */ }
    }
}
