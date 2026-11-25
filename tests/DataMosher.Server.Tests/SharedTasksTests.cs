namespace DataMosher.Server.Tests;

/// <summary>Les extractions partagées par clé, et leur abandon quand plus personne ne les attend.</summary>
public sealed class SharedTasksTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>
    /// La dernière demande abandonne : sa tâche quitte la liste avant d'être
    /// annulée. Une demande de la même clé qui arrive à cet instant précis
    /// lance sa propre tâche, et reçoit son image, au lieu de rejoindre la
    /// tâche annulée et d'échouer avec elle (une 500 et une image cassée).
    /// </summary>
    [Fact]
    public async Task A_Request_Arriving_While_The_Last_One_Gives_Up_Gets_Its_Own_Task()
    {
        var tasks = new SharedTasks();
        int started = 0;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string?> Start(CancellationToken token)
        {
            if (Interlocked.Increment(ref started) == 1)
            {
                firstStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return "image";
        }

        Task<string?>? late = null;
        tasks.Abandoning = key => late = tasks.RunAsync(key, Start, CancellationToken.None, CancellationToken.None);

        using var abandon = new CancellationTokenSource();
        var first = tasks.RunAsync("f12", Start, CancellationToken.None, abandon.Token);
        await firstStarted.Task.WaitAsync(Patience);
        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        Assert.NotNull(late);
        Assert.Equal("image", await late.WaitAsync(Patience));
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task Requests_That_Arrive_Together_Share_One_Task()
    {
        var tasks = new SharedTasks();
        int started = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string?> Start(CancellationToken token)
        {
            Interlocked.Increment(ref started);
            await release.Task.WaitAsync(token);
            return "image";
        }

        var requests = Enumerable.Range(0, 3).Select(_ => tasks.RunAsync("f3", Start, CancellationToken.None, CancellationToken.None)).ToList();
        release.TrySetResult();
        Assert.All(await Task.WhenAll(requests).WaitAsync(Patience), image => Assert.Equal("image", image));
        Assert.Equal(1, started);
    }
}
