using DataGlitchCore.Core;

namespace DataMosher.Core.Tests;

/// <summary>Le rendu en flux, recueilli en mémoire pour l'examiner : réservé aux tests.</summary>
internal static class AviRender
{
    public static byte[] ToBytes(FileBuffer source, SequenceScript script)
    {
        using var output = new MemoryStream();
        AviWriter.WriteAsync(source, script, output).GetAwaiter().GetResult();
        return output.ToArray();
    }
}
