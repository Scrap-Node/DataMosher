using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace DataMosher.Server;

/// <summary>
/// Les vidéos importées. Chacune coûte deux fois la taille de son AVI en mémoire
/// et un dossier de travail sur disque : on n'en garde que quelques-unes, on
/// oublie celles qu'on ne touche plus, et leur dossier part avec elles.
/// </summary>
public sealed class MoshSessionStore : IDisposable
{
    public const int MaxSessions = 3;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, MoshSession> _sessions = new();
    private readonly Lock _evict = new();

    public MoshSessionStore(TimeProvider time)
    {
        _time = time;
        Root = Path.Combine(Path.GetTempPath(), "DataMosher", Guid.NewGuid().ToString("N")[..12]);
    }

    /// <summary>Dossier de travail de ce process : un sous-dossier par vidéo importée.</summary>
    public string Root { get; }

    public int Count => _sessions.Count;

    /// <summary>Un dossier neuf pour la prochaine vidéo, et son identifiant.</summary>
    public (string Id, string Directory) Reserve()
    {
        string id = Guid.NewGuid().ToString("N");
        string dir = Path.Combine(Root, id);
        System.IO.Directory.CreateDirectory(dir);
        return (id, dir);
    }

    /// <summary>
    /// Fait de la place pour une vidéo de plus, AVANT de la charger : si le
    /// store est plein, la moins récemment utilisée part tout de suite, et la
    /// mémoire qu'elle tenait est rendue au système avant la nouvelle
    /// allocation. Sans ça, l'éviction n'avait lieu qu'à l'ajout, une fois le
    /// nouveau fichier en mémoire à côté des trois autres.
    /// </summary>
    /// <returns>Le nombre de vidéos oubliées.</returns>
    public int MakeRoom()
    {
        int removed = 0;
        lock (_evict)
        {
            while (_sessions.Count >= MaxSessions)
            {
                var oldest = _sessions.Values.MinBy(s => s.LastUse);
                if (oldest is null || !Remove(oldest.Id)) break;
                removed++;
            }
        }
        // Un buffer, c'est deux tableaux de la taille du fichier, sur le tas des
        // gros objets : sans collecte complète, ils restent alloués pendant que
        // le suivant se charge. Une fois par import, au plus.
        if (removed > 0) GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        return removed;
    }

    public MoshSession Add(MoshSession session)
    {
        session.LastUse = _time.GetTimestamp();
        lock (_evict)
        {
            // Plein malgré MakeRoom (deux imports en même temps) : la moins
            // récemment utilisée laisse sa place
            while (_sessions.Count >= MaxSessions)
            {
                var oldest = _sessions.Values.MinBy(s => s.LastUse);
                if (oldest is null) break;
                Remove(oldest.Id);
            }
            _sessions[session.Id] = session;
        }
        return session;
    }

    public MoshSession? Get(string id)
    {
        if (!_sessions.TryGetValue(id, out var session)) return null;
        session.LastUse = _time.GetTimestamp();
        return session;
    }

    public bool Remove(string id)
    {
        if (!_sessions.TryRemove(id, out var session)) return false;
        // un MP4 en cours d'encodage s'arrête avec sa vidéo
        session.DiscardExport();
        TryDelete(session.Directory);
        return true;
    }

    /// <summary>Oublie les vidéos restées sans requête plus longtemps que <see cref="IdleTimeout"/>.</summary>
    public int Sweep()
    {
        int removed = 0;
        foreach (var session in _sessions.Values)
        {
            if (_time.GetElapsedTime(session.LastUse) > IdleTimeout && Remove(session.Id))
                removed++;
        }
        return removed;
    }

    /// <summary>Un dossier de travail, supprimé au mieux : sous Windows, un fichier encore ouvert l'en empêche.</summary>
    public static void TryDelete(string? path)
    {
        if (path is null) return;
        try
        {
            if (System.IO.Directory.Exists(path)) System.IO.Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>À l'arrêt de l'application, tout le dossier de travail part.</summary>
    public void Dispose()
    {
        foreach (var session in _sessions.Values) session.DiscardExport();
        _sessions.Clear();
        TryDelete(Root);
    }
}

/// <summary>Passe le balai toutes les cinq minutes.</summary>
internal sealed class MoshSessionSweeper(MoshSessionStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) store.Sweep();
        }
        catch (OperationCanceledException)
        {
            // arrêt de l'hôte
        }
    }
}
