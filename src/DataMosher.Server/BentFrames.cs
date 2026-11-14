using DataGlitchCore.Core;
using DataMosher.Core;

namespace DataMosher.Server;

/// <summary>
/// Les frames qu'une passe de destruction touche (spec du buffer de
/// DataGlitchCore, §11). Calculées une fois, à l'application, en parcourant
/// ensemble les plages de la passe et les frames, triées toutes les deux :
/// linéaire, là où l'ancien calcul cherchait la frame de chaque écriture une
/// à une. Rangées avec la passe, dans son AppData, sous forme d'un bitset :
/// les marques se refont par union, sans relire de segment.
/// </summary>
internal static class BentFrames
{
    /// <summary>Les frames dont la zone destructible recoupe au moins une plage.</summary>
    public static bool[] Touched(IReadOnlyList<VideoFrame> frames, IEnumerable<ByteRange> runs)
    {
        var marks = new bool[frames.Count];
        int f = 0;
        foreach (var run in runs)
        {
            // les frames qui finissent avant la plage ne peuvent plus être touchées
            while (f < frames.Count && FrameEnd(frames[f]) <= run.Start) f++;
            for (int g = f; g < frames.Count && frames[g].DestroyableStart < run.End; g++)
            {
                if (frames[g].DestroyableLength > 0 && FrameEnd(frames[g]) > run.Start) marks[g] = true;
            }
        }
        return marks;
    }

    private static long FrameEnd(VideoFrame frame) => frame.DestroyableStart + Math.Max(0, frame.DestroyableLength);

    /// <summary>Le bitset, en base64 : un bit par frame, la frame 0 dans le bit de poids faible du premier octet.</summary>
    public static string Encode(bool[] marks)
    {
        var bytes = new byte[(marks.Length + 7) / 8];
        for (int i = 0; i < marks.Length; i++)
            if (marks[i]) bytes[i >> 3] |= (byte)(1 << (i & 7));
        return Convert.ToBase64String(bytes);
    }

    public static bool[] Decode(string data, int frames)
    {
        var bytes = Convert.FromBase64String(data);
        var marks = new bool[frames];
        for (int i = 0; i < frames && (i >> 3) < bytes.Length; i++)
            marks[i] = (bytes[i >> 3] & (1 << (i & 7))) != 0;
        return marks;
    }

    /// <summary>
    /// La fusion des AppData de passes qui entrent dans la base du journal
    /// (spec §7) : l'union de leurs bitsets. Une passe sans AppData n'ajoute rien.
    /// </summary>
    public static Func<IReadOnlyList<string?>, string?> Merger(int frames) => data =>
    {
        var marks = new bool[frames];
        foreach (var item in data)
            if (item is not null) Union(marks, Decode(item, frames));
        return Encode(marks);
    };

    /// <summary>Ajoute à <paramref name="into"/> les frames de <paramref name="marks"/>.</summary>
    public static void Union(bool[] into, bool[] marks)
    {
        for (int i = 0; i < into.Length && i < marks.Length; i++)
            if (marks[i]) into[i] = true;
    }
}
