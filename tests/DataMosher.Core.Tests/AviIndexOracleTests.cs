using DataGlitchCore.Core;
using Xunit.Sdk;

namespace DataMosher.Core.Tests;

/// <summary>
/// L'oracle de l'index des frames (spec dataglitchcore-buffer, §13.1) : lu par
/// ByteView, AviIndex trouve exactement les frames que trouvait la lecture sur
/// tout le fichier (ReferenceAviIndex), ou refuse le fichier avec le même
/// message. Sur des AVI de ffmpeg, intacts ou abîmés au hasard : en-têtes,
/// index, débuts de frame, fichiers coupés.
///
/// Une seed qui échoue se rejoue seule : <c>DM_ORACLE_SEED=12 dotnet test --filter AviIndexOracle</c>.
/// </summary>
public sealed class AviIndexOracleTests
{
    private static readonly Lazy<byte[][]> Fixtures = new(() =>
    [
        AviFixtures.Generate(),
        AviFixtures.Generate(frameCount: 37, gopSize: 7, width: 64, height: 48),
        AviFixtures.GenerateWithAudio(frameCount: 12, gopSize: 4),
    ]);

    public static TheoryData<int> Seeds()
    {
        var data = new TheoryData<int>();
        if (int.TryParse(Environment.GetEnvironmentVariable("DM_ORACLE_SEED"), out int only))
        {
            data.Add(only);
            return data;
        }
        int count = int.TryParse(Environment.GetEnvironmentVariable("DM_ORACLE_SEEDS"), out int n) && n > 0 ? n : 100;
        for (int i = 0; i < count; i++) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Parse_Finds_The_Same_Frames_Or_The_Same_Refusal(int seed)
    {
        var rng = new Random(seed);
        var bytes = (byte[])Fixtures.Value[rng.Next(Fixtures.Value.Length)].Clone();
        string damage = Damage(rng, bytes, out bytes);
        var buffer = FileBuffer.FromBytes("x.avi", bytes);

        try
        {
            Same(() => ReferenceAviIndex.Parse(bytes), () => AviIndex.Parse(buffer));
            Same(() => ReferenceAviIndex.ReadFrameRate(bytes), () => AviIndex.ReadFrameRate(buffer));
        }
        catch (Exception ex)
        {
            throw new XunitException($"Oracle d'AviIndex : seed {seed} ({damage}). " +
                                     $"Pour rejouer : DM_ORACLE_SEED={seed} dotnet test --filter AviIndexOracle\n\n{ex}");
        }
    }

    [Fact]
    public void The_VOP_Search_Finds_What_IndexOf_Finds_Wherever_The_Code_Sits()
    {
        // au début, à cheval sur deux fenêtres de recherche, tout au bout, absent, en double
        int w = AviIndex.VopSearchWindow;
        int[] lengths = [0, 3, 4, 5, 8, w - 1, w, w + 1, 3 * w + 7];
        byte[] code = [0, 0, 1, 0xB6];
        var rng = new Random(3);
        foreach (int length in lengths)
        {
            var positions = new List<int?> { null, 0, length - 4, length - 5, w - 4, w - 3, w - 2, w - 1, w, 2 * w - 2 };
            foreach (int? at in positions)
            {
                if (at is int p && (p < 0 || p + 4 > length)) continue;
                var payload = new byte[length];
                rng.NextBytes(payload);
                // pas de faux code dans le bruit : seulement celui qu'on pose
                for (int i = 0; i + 4 <= length; i++)
                    if (payload.AsSpan(i, 4).SequenceEqual(code)) payload[i] ^= 0xFF;
                if (at is int q) code.CopyTo(payload, q);
                if (at is int r && r + 2 * w < length) code.CopyTo(payload, r + w); // un second, plus loin

                // la charge utile au milieu d'un fichier, pas à l'offset 0
                var file = new byte[length + 20];
                payload.CopyTo(file, 11);
                var view = FileBuffer.FromBytes("x.avi", file).Current;

                Assert.Equal(payload.AsSpan().IndexOf(code), AviIndex.IndexOfVop(view, 11, length));
            }
        }
    }

    /// <summary>Le même résultat, ou la même exception avec le même message.</summary>
    private static void Same<T>(Func<T> expected, Func<T> actual)
    {
        T? want = default, got = default;
        Exception? wantError = null, gotError = null;
        try { want = expected(); } catch (Exception ex) { wantError = ex; }
        try { got = actual(); } catch (Exception ex) { gotError = ex; }

        if (wantError is null)
        {
            Assert.Null(gotError);
            // la garde mesurée sur l'en-tête VOP est venue après la référence, qui
            // garde les 8 octets d'alors : elle a ses propres tests (VopHeaderGuardTests)
            if (want is IEnumerable<VideoFrame> frames)
                Assert.Equal(frames, ((IEnumerable<VideoFrame>)got!).Select(f => f with { HeaderGuard = VideoFrame.VopHeaderGuard }));
            else Assert.Equal(want, got);
            return;
        }
        Assert.NotNull(gotError);
        Assert.Equal(wantError.GetType(), gotError.GetType());
        if (wantError is AviFormatException) Assert.Equal(wantError.Message, gotError.Message);
    }

    /// <summary>Abîme le fichier : quelques octets au hasard, surtout là où l'index se lit, et parfois une coupure.</summary>
    private static string Damage(Random rng, byte[] bytes, out byte[] damaged)
    {
        var notes = new List<string>();
        int hits = rng.Next(4) == 0 ? 0 : rng.Next(1, 6);
        for (int k = 0; k < hits; k++)
        {
            // en-têtes au début, index à la fin, ou n'importe où
            int at = rng.Next(3) switch
            {
                0 => rng.Next(0, Math.Min(400, bytes.Length)),
                1 => rng.Next(Math.Max(0, bytes.Length - 2000), bytes.Length),
                _ => rng.Next(0, bytes.Length),
            };
            int len = Math.Min(bytes.Length - at, rng.Next(1, 5));
            rng.NextBytes(bytes.AsSpan(at, len));
            // un code VOP posé exprès, pour déplacer celui d'une frame
            if (rng.Next(6) == 0 && at + 4 <= bytes.Length) new byte[] { 0, 0, 1, 0xB6 }.CopyTo(bytes, at);
            notes.Add($"{len} o à {at}");
        }
        damaged = bytes;
        if (rng.Next(5) == 0)
        {
            int cut = rng.Next(0, bytes.Length);
            damaged = bytes[..cut];
            notes.Add($"coupé à {cut}");
        }
        return notes.Count == 0 ? "intact" : string.Join(", ", notes);
    }
}
