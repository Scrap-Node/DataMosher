using DataMosher.Server;
using Photino.NET;

namespace DataMosher.Desktop;

/// <summary>
/// « Enregistrer sous » par le dialogue natif de Photino : la WebView ne sait
/// pas télécharger un fichier comme un navigateur, c'est donc le serveur qui
/// demande où l'écrire, puis l'écrit lui-même.
///
/// Photino ne pré-remplit pas le nom du fichier : son <c>defaultPath</c> n'est
/// qu'un dossier, sur macOS comme sous Windows. Le nom proposé passe donc dans
/// le titre, et le dernier dossier choisi est repris à l'export suivant.
/// </summary>
internal sealed class PhotinoSaveFileDialog : ISaveFileDialog
{
    private PhotinoWindow? _window;
    private string? _lastDirectory;

    /// <summary>La fenêtre naît après le serveur : elle se présente une fois ouverte.</summary>
    public void Attach(PhotinoWindow window) => _window = window;

    public async Task<string?> AskAsync(string suggestedName, SaveFileType type, CancellationToken ct)
    {
        var window = _window ?? throw new InvalidOperationException("La fenêtre de l'application n'est pas encore ouverte.");

        // ShowSaveFile passe lui-même sur le thread de la fenêtre (Invoke), où
        // le dialogue doit s'ouvrir ; la version async l'attend sur le pool.
        string? path = await window.ShowSaveFileAsync(
            $"Enregistrer « {suggestedName} »",
            _lastDirectory ?? DefaultDirectory(),
            [(type.Name, [type.Extension])]);

        if (string.IsNullOrEmpty(path)) return null;
        _lastDirectory = Path.GetDirectoryName(path);
        return path;
    }

    /// <summary>Téléchargements, là où un navigateur aurait rangé l'export ; Documents à défaut.</summary>
    private static string DefaultDirectory()
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }
}
