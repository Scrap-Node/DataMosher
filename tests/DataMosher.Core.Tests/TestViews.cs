using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

/// <summary>Un état de fichier lu en entier : réservé aux tests.</summary>
internal static class TestViews
{
    public static byte[] ReadAll(this ByteView view)
    {
        var bytes = new byte[view.Length];
        view.Read(0, bytes);
        return bytes;
    }
}
