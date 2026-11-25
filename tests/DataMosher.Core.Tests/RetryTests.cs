namespace DataMosher.Core.Tests;

public class RetryTests
{
    [Fact]
    public void A_File_Held_For_A_Moment_Is_Retried_Until_It_Is_Released()
    {
        int calls = 0;
        Retry.WhileLocked(() =>
        {
            if (++calls < 3) throw new UnauthorizedAccessException("retenu par l'indexeur");
        });
        Assert.Equal(3, calls);

        calls = 0;
        Retry.WhileLocked(() =>
        {
            if (++calls < 2) throw new IOException("fichier en cours d'utilisation");
        });
        Assert.Equal(2, calls);
    }

    [Fact]
    public void A_Missing_File_Or_A_File_Held_For_Good_Is_Not_Hidden()
    {
        int calls = 0;
        Assert.Throws<FileNotFoundException>(() => Retry.WhileLocked(() =>
        {
            calls++;
            throw new FileNotFoundException("parti");
        }));
        Assert.Equal(1, calls);

        calls = 0;
        Assert.Throws<UnauthorizedAccessException>(() => Retry.WhileLocked(() =>
        {
            calls++;
            throw new UnauthorizedAccessException("retenu pour de bon");
        }));
        Assert.Equal(Retry.Delays.Length + 1, calls);
    }
}
