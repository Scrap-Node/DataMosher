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
