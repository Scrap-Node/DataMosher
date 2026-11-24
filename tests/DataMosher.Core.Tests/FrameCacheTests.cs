namespace DataMosher.Core.Tests;

public class FrameCacheTests
{
    private static FrameCache NewCache() =>
        new(Directory.CreateTempSubdirectory("datamosher-cache-").FullName);

    [Fact]
    public void TryGet_Is_False_Until_Something_Is_Written_At_Reserve()
    {
        var cache = NewCache();

        Assert.False(cache.TryGet("frame-0", out _));

        string path = cache.Reserve("frame-0");
        File.WriteAllBytes(path, [1, 2, 3]);

        Assert.True(cache.TryGet("frame-0", out string found));
        Assert.Equal(path, found);
    }

    [Fact]
    public void Reserve_Creates_The_Cache_Directory_If_Missing()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"datamosher-cache-{Guid.NewGuid():N}");
        var cache = new FrameCache(dir);
        Assert.False(Directory.Exists(dir));

        cache.Reserve("x");

        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void Different_Keys_Map_To_Different_Paths()
    {
        var cache = NewCache();
        Assert.NotEqual(cache.PathFor("a"), cache.PathFor("b"));
    }

    [Fact]
    public void Sanitizes_Path_Separators_In_Keys()
    {
        // Une clé mal formée ne doit jamais pouvoir sortir du dossier de
        // cache (pas de vrai risque de traversal ici puisque Path.Combine
        // gère déjà ça, mais le nom de fichier obtenu doit rester plausible).
        var cache = NewCache();
        string path = cache.PathFor("../../etc/passwd");

        Assert.StartsWith(cache.Directory, path);
        Assert.DoesNotContain("..", Path.GetFileName(path));
    }

    [Fact]
    public void Clear_Removes_Cached_Files_And_The_Directory()
    {
        var cache = NewCache();
        File.WriteAllBytes(cache.Reserve("x"), [1]);

        cache.Clear();

        Assert.False(Directory.Exists(cache.Directory));
        Assert.False(cache.TryGet("x", out _));
    }

    [Fact]
    public void Clear_On_A_Never_Used_Cache_Does_Not_Throw()
    {
        var cache = new FrameCache(Path.Combine(Path.GetTempPath(), $"datamosher-cache-unused-{Guid.NewGuid():N}"));
        cache.Clear(); // pas d'exception même si le dossier n'a jamais existé
    }

    [Fact]
    public void An_Entry_Being_Written_Is_Invisible_Until_It_Is_Committed()
    {
        var cache = new FrameCache(Path.Combine(Path.GetTempPath(), $"datamosher-cache-{Guid.NewGuid():N}"));
        try
        {
            string temp = cache.TempPathFor("f12");
            File.WriteAllBytes(temp, [1, 2]);
            Assert.False(cache.TryGet("f12", out _));

            string path = cache.Commit(temp, "f12");
            Assert.True(cache.TryGet("f12", out string found));
            Assert.Equal(path, found);
            Assert.False(File.Exists(temp));
            Assert.Equal([1, 2], File.ReadAllBytes(path));

            // une seconde extraction de la même image garde la première, et ne laisse rien derrière elle
            string again = cache.TempPathFor("f12");
            File.WriteAllBytes(again, [1, 2]);
            Assert.Equal(path, cache.Commit(again, "f12"));
            Assert.False(File.Exists(again));
            Assert.Single(Directory.GetFiles(cache.Directory));

            // rien d'écrit : rien de publié
            Assert.Throws<FileNotFoundException>(() => cache.Commit(cache.TempPathFor("f13"), "f13"));
            Assert.False(cache.TryGet("f13", out _));
        }
        finally
        {
            cache.Clear();
        }
    }
}
