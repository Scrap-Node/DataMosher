namespace DataMosher.Core;

/// <summary>
/// Quelques nouvelles tentatives brèves, pour un renommage ou une suppression
/// qu'un autre processus retient un instant. Sous Windows, un antivirus ou
/// l'indexeur ouvre souvent un fichier qu'on vient d'écrire : le renommer, ou
/// renommer son dossier, échoue alors avec un accès refusé, le temps qu'il le
/// relâche.
/// </summary>
public static class Retry
{
    /// <summary>Les attentes entre deux tentatives : un peu plus d'une seconde en tout.</summary>
    internal static readonly TimeSpan[] Delays =
        [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(700)];

    /// <summary>
    /// Exécute <paramref name="action"/>, et la retente après une courte
    /// attente tant qu'elle échoue sur un fichier retenu (accès refusé, ou
    /// fichier en cours d'utilisation). La dernière erreur passe telle quelle.
    /// </summary>
    public static void WhileLocked(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < Delays.Length && IsLocked(ex))
            {
                Thread.Sleep(Delays[attempt]);
            }
        }
    }

    /// <summary>Accès refusé, ou fichier en cours d'utilisation, mais pas un fichier introuvable.</summary>
    private static bool IsLocked(Exception ex) =>
        ex is UnauthorizedAccessException
        || (ex is IOException && ex is not FileNotFoundException and not DirectoryNotFoundException);
}
