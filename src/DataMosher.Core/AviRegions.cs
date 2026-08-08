using DataGlitchCore.Core;

namespace DataMosher.Core;

/// <summary>Quelles frames contribuent à la zone destructible d'une passe de
/// databending. Filtre les FRAMES, pas des fractions de fichier : le mapping
/// frame → octet n'est pas linéaire (tailles de payload variables), une
/// portée en fractions de fichier mentirait sur ce qu'elle cible vraiment.</summary>
public enum FrameScope
{
    /// <summary>Toutes les frames vidéo.</summary>
    All,

    /// <summary>Seulement les I-frames — bender une I-frame empoisonne tout
    /// son GOP jusqu'à la suivante, l'effet le plus spectaculaire.</summary>
    KeyframesOnly,

    /// <summary>Seulement les P-frames.</summary>
    InterFramesOnly,

    /// <summary>Seulement la frame sous la tête de lecture (voir <paramref name="currentFrame"/>
    /// dans <see cref="AviRegions.Build"/>) — pour doser précisément.</summary>
    CurrentFrame,
}

/// <summary>
/// Traduit "quelles frames" (<see cref="FrameScope"/>, un concept vidéo) en
/// "quels octets" (<see cref="DestructionMask"/>, agnostique au format) — le
/// pont entre <see cref="AviIndex"/> et <see cref="DestructionEngine"/>.
/// </summary>
public static class AviRegions
{
    /// <summary>
    /// Construit le masque à partir des frames dans la portée demandée.
    /// Chaque frame retenue contribue exactement
    /// <c>[frame.DestroyableStart, frame.DestroyableStart + frame.DestroyableLength)</c> —
    /// jamais <c>PayloadStart</c> directement, qui inclurait le préfixe VOP
    /// protégé (voir la preuve dans le plan). Les frames trop courtes pour
    /// porter ce préfixe (<c>DestroyableLength &lt;= 0</c>, typiquement une
    /// I-frame minuscule) sont écartées plutôt que de produire une région
    /// vide ou de longueur négative.
    /// </summary>
    /// <param name="currentFrame">Numéro de la frame ciblée quand
    /// <paramref name="scope"/> vaut <see cref="FrameScope.CurrentFrame"/> ;
    /// ignoré sinon.</param>
    public static DestructionMask Build(IReadOnlyList<VideoFrame> frames, FrameScope scope, int currentFrame = -1)
    {
        var ranges = new List<ByteRange>(frames.Count);
        foreach (var frame in frames)
        {
            if (!InScope(frame, scope, currentFrame)) continue;
            if (frame.DestroyableLength <= 0) continue;
            ranges.Add(new ByteRange(frame.DestroyableStart, frame.DestroyableStart + frame.DestroyableLength));
        }
        return DestructionMask.FromRegions(ranges);
    }

    private static bool InScope(VideoFrame frame, FrameScope scope, int currentFrame) => scope switch
    {
        FrameScope.All => true,
        FrameScope.KeyframesOnly => frame.IsKeyframe,
        FrameScope.InterFramesOnly => !frame.IsKeyframe,
        FrameScope.CurrentFrame => frame.Number == currentFrame,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };
}
