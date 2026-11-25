namespace DataMosher.Core;

/// <summary>
/// Cache disque adressé par clé (fournie par l'appelant, typiquement un
/// hash) pour les vignettes et les aperçus par frame : coûteux à
/// régénérer (un aller-retour ffmpeg complet), bon marché à garder entre
/// deux consultations. Générique côté vidéo — ne sait rien du script ni du
/// hachage utilisé pour construire les clés (voir le plan : vignettes =
/// clé par frame d'origine, aperçu = clé par (hash du script, n° de frame)).
/// </summary>
public sealed class FrameCache(string directory)
{
    public string Directory { get; } = directory;

    /// <summary>Chemin du fichier en cache pour cette clé — peut ne pas
    /// exister, voir <see cref="TryGet"/>.</summary>
    public string PathFor(string key) => Path.Combine(Directory, Sanitize(key));

    public bool TryGet(string key, out string path)
    {
        path = PathFor(key);
        return File.Exists(path);
    }

    /// <summary>Indique où écrire pour peupler le cache (crée le dossier au
    /// besoin) — n'écrit rien elle-même : les extracteurs ffmpeg écrivent
    /// directement au bon endroit plutôt que d'être copiés après coup.</summary>
    public string Reserve(string key)
    {
        System.IO.Directory.CreateDirectory(Directory);
        return PathFor(key);
    }

    /// <summary>
    /// Où écrire une entrée avant de la publier : un fichier caché du même
    /// dossier, à un nom unique. Tant que <see cref="Commit"/> ne l'a pas
    /// renommé, <see cref="TryGet"/> ne le voit pas : une extraction
    /// interrompue (requête abandonnée, vidéo fermée, ffmpeg tué) ne laisse
    /// jamais une image à moitié écrite passer pour prête.
    /// </summary>
    public string TempPathFor(string key)
    {
        System.IO.Directory.CreateDirectory(Directory);
        return Path.Combine(Directory, $".{Sanitize(key)}.{Guid.NewGuid():N}.tmp");
    }

    /// <summary>Un dossier caché, à un nom unique, pour écrire plusieurs entrées d'un coup avant de les publier.</summary>
    public string TempDirectory()
    {
        string path = Path.Combine(Directory, $".lot-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Publie sous <paramref name="key"/> le fichier écrit à
    /// <paramref name="tempPath"/>, par un renommage : tout ou rien. Une entrée
    /// déjà publiée (deux extractions de la même image) est gardée, et le
    /// fichier temporaire supprimé.
    /// </summary>
    /// <returns>Le chemin de l'entrée.</returns>
    /// <exception cref="FileNotFoundException">Rien n'a été écrit à <paramref name="tempPath"/>.</exception>
    public string Commit(string tempPath, string key)
    {
        string path = PathFor(key);
        if (!File.Exists(tempPath)) throw new FileNotFoundException("Aucune image écrite pour cette entrée du cache.");
        Retry.WhileLocked(() =>
        {
            try
            {
                File.Move(tempPath, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // publiée entre-temps par une autre extraction, des mêmes octets
                File.Delete(tempPath);
            }
        });
        return path;
    }

    public void Clear()
    {
        if (System.IO.Directory.Exists(Directory))
            System.IO.Directory.Delete(Directory, recursive: true);
    }

    private static string Sanitize(string key)
    {
        // Les clés attendues sont des hex de hash ou des identifiants de
        // frame : jamais de séparateur de chemin en pratique, mais on ne
        // fait pas confiance à l'appelant pour autant. Les séparateurs sont
        // remplacés d'abord ; ".." est traité à part, sans quoi "../.."
        // survivrait au remplacement des seuls séparateurs.
        var invalid = Path.GetInvalidFileNameChars();
        Span<char> buffer = key.Length <= 256 ? stackalloc char[key.Length] : new char[key.Length];
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            buffer[i] = Array.IndexOf(invalid, c) >= 0 ? '_' : c;
        }
        return new string(buffer).Replace("..", "__");
    }
}
