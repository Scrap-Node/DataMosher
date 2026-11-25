namespace DataMosher.Server;

/// <summary>
/// Des tâches partagées par clé : deux demandes de la même image attendent la
/// même extraction au lieu de lancer chacune son ffmpeg. Une demande
/// abandonnée (le navigateur passe à la frame suivante) cesse seulement
/// d'attendre ; l'extraction s'arrête quand plus aucune demande ne l'attend,
/// ou avec le jeton commun (la vidéo se ferme).
/// </summary>
internal sealed class SharedTasks
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _running = new();

    private sealed class Entry(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public Task<string?> Task { get; set; } = null!;
        public int Waiters { get; set; }
    }

    /// <summary>Extractions en cours : pour les tests.</summary>
    public int Running
    {
        get
        {
            lock (_lock) return _running.Count;
        }
    }

    /// <summary>
    /// Attend la tâche de <paramref name="key"/>, lancée par <paramref name="start"/>
    /// si aucune ne tourne.
    /// </summary>
    /// <param name="key">Ce qui se calcule : deux demandes de la même clé partagent la tâche.</param>
    /// <param name="start">Lance la tâche, avec un jeton annulé quand plus personne ne l'attend, ou avec <paramref name="shared"/>.</param>
    /// <param name="shared">Arrête toutes les tâches : la fermeture de la vidéo.</param>
    /// <param name="ct">Cette demande : l'annuler cesse de l'attendre.</param>
    public async Task<string?> RunAsync(
        string key, Func<CancellationToken, Task<string?>> start, CancellationToken shared, CancellationToken ct)
    {
        Entry entry;
        lock (_lock)
        {
            if (!_running.TryGetValue(key, out entry!) || entry.Cts.IsCancellationRequested)
            {
                var created = new Entry(CancellationTokenSource.CreateLinkedTokenSource(shared));
                created.Task = System.Threading.Tasks.Task.Run(() => start(created.Cts.Token));
                _running[key] = created;
                // jamais dans ce verrou : la suite passe par le pool
                _ = created.Task.ContinueWith(_ => Forget(key, created), CancellationToken.None,
                    TaskContinuationOptions.RunContinuationsAsynchronously, TaskScheduler.Default);
                entry = created;
            }
            entry.Waiters++;
        }

        try
        {
            return await entry.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            bool abandon;
            lock (_lock)
            {
                abandon = --entry.Waiters == 0 && !entry.Task.IsCompleted;
                // Sous le même verrou que la décision : la tâche quitte la liste
                // avant d'être annulée. Une demande de la même clé qui arrive
                // entre les deux lance la sienne, au lieu de rejoindre celle-ci
                // et d'être annulée avec elle.
                if (abandon && _running.TryGetValue(key, out var current) && current == entry) _running.Remove(key);
            }
            if (abandon)
            {
                Abandoning?.Invoke(key);
                Cancel(entry);
            }
        }
    }

    /// <summary>
    /// Pour les tests : appelée quand une tâche que plus personne n'attend
    /// va être annulée, entre le moment où elle quitte la liste et son
    /// annulation. De quoi faire arriver une demande de la même clé à cet instant.
    /// </summary>
    internal Action<string>? Abandoning { get; set; }

    private void Forget(string key, Entry entry)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(key, out var current) && current == entry) _running.Remove(key);
        }
        entry.Cts.Dispose();
    }

    private static void Cancel(Entry entry)
    {
        try
        {
            entry.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // la tâche a fini entre-temps
        }
    }
}
