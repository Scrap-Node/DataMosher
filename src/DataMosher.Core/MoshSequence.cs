using DataGlitchCore.Core;

namespace DataMosher.Core;

/// <summary>
/// Le montage (<see cref="SequenceScript"/>, dans DataGlitchCore) appliqué à
/// une vidéo : ses unités sont les frames, numérotées comme
/// <see cref="AviIndex.Parse"/> les rend, et ses unités clés les I-frames, que
/// « P-frames seulement » laisse de côté au collage.
/// </summary>
public static class MoshSequence
{
    /// <summary>La séquence de sortie : pour chaque frame du rendu, la frame
    /// source dont elle recopie le chunk, et la position, sur la timeline
    /// d'origine, où elle joue.</summary>
    public static SequenceOutput Expand(IReadOnlyList<VideoFrame> frames, SequenceScript script) =>
        script.EffectivePlan().Expand(frames.Count, IsKeyframe(frames));

    public static Func<int, bool> IsKeyframe(IReadOnlyList<VideoFrame> frames) => i => frames[i].IsKeyframe;

    /// <summary>Ce qu'une frame occupe dans le rendu d'<see cref="AviWriter"/> :
    /// son chunk (en-tête, données, octet de bourrage) et son entrée d'index.</summary>
    public static long RenderedBytes(VideoFrame frame) => 8 + frame.Length + (frame.Length & 1) + 16;
}
