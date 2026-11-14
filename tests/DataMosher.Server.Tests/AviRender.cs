using DataGlitchCore.Core;
using DataMosher.Core;

namespace DataMosher.Server.Tests;

/// <summary>Le rendu en flux, recueilli en mémoire pour comparer un export : réservé aux tests.</summary>
internal static class AviRender
{
    public static async Task<byte[]> ToBytesAsync(FileBuffer source, SequenceScript script)
    {
        using var output = new MemoryStream();
        await AviWriter.WriteAsync(source, script, output);
        return output.ToArray();
    }
}
