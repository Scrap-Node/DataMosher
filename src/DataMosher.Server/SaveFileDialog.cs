namespace DataMosher.Server;

/// <summary>
/// Le dialogue « Enregistrer sous » de l'application native. Seul l'hôte natif
/// (DataMosher.Desktop) en enregistre un : sans lui, l'export passe par le
/// téléchargement du navigateur.
///
/// Le chemin ne vient jamais de la requête HTTP, seulement de ce dialogue :
/// l'API n'écrit que là où l'utilisateur l'a choisi.
/// </summary>
public interface ISaveFileDialog
{
    /// <summary>Demande où enregistrer ; null si l'utilisateur annule.</summary>
    /// <param name="suggestedName">Le nom proposé.</param>
    /// <param name="type">Le type de fichier, pour le filtre du dialogue.</param>
    /// <param name="ct">Annulation de la requête.</param>
    Task<string?> AskAsync(string suggestedName, SaveFileType type, CancellationToken ct);
}

/// <summary>Un type de fichier : son nom affiché et son extension, point compris (« .mp4 »).</summary>
public sealed record SaveFileType(string Name, string Extension)
{
    /// <summary>Le chemin choisi, complété de l'extension si le dialogue l'a laissé sans.</summary>
    public string Complete(string path) =>
        path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? path : path + Extension;
}
