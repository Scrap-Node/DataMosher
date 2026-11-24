using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using DataGlitchCore.Core;

namespace DataMosher.Core;

/// <summary>
/// Reconstruit un AVI complet en appliquant un <see cref="SequenceScript"/> au
/// buffer source. Stratégie délibérément conservatrice : tout ce qui n'est
/// pas explicitement compris (JUNK, INFO, vprp, en-têtes de flux...) est
/// recopié OCTET POUR OCTET depuis l'original, à sa place d'origine — seuls
/// "movi" et "idx1" sont entièrement reconstruits, et seuls
/// <c>avih.dwTotalFrames</c>, le <c>dwLength</c> du flux vidéo et la taille
/// globale RIFF sont patchés en place. Comme tout ce qui précède "movi" n'est
/// jamais déplacé (même décalage qu'à l'origine), ces correctifs peuvent
/// cibler les mêmes offsets que ceux relevés dans le fichier source.
///
/// Toujours reconstruit à partir de <c>source.Current</c> (jamais d'un
/// instantané mis en cache) : si le databending par octets a déjà modifié le
/// buffer, c'est cette version-là qui est reconstruite — les deux couches se
/// composent (voir le plan).
///
/// Le rendu s'écrit en flux : les tailles se déduisent des frames et du
/// montage avant d'écrire le premier octet, et rien n'est tenu en mémoire
/// au-delà d'un morceau d'1 Mio. L'ancien rendu en mémoire coûtait environ
/// trois fois la taille de l'AVI (DataMosher#10).
///
/// La structure du fichier (<see cref="AviLayout"/>) peut être relevée une
/// fois, à l'import : une passe de destruction ne touche jamais aux en-têtes,
/// à l'index ni aux en-têtes VOP (<see cref="AviRegions"/>), et le rendu n'a
/// plus à relire ces milliers de petits morceaux à travers les couches du
/// buffer. Les octets recopiés se lisent par blocs d'1 Mio, qui servent
/// toutes les frames voisines.
/// </summary>
public static class AviWriter
{
    /// <summary>Taille des écritures : autant de points où une annulation peut arrêter le rendu.</summary>
    private const int ChunkSize = 1024 * 1024;

    /// <summary>
    /// Taille des lectures de la source : une lecture à travers les couches du
    /// buffer coûte un accès par couche, quelle que soit sa taille. Lues une à
    /// une, les frames d'une longue vidéo en coûtaient des milliers.
    /// </summary>
    private const int ReadAheadSize = 1024 * 1024;

    /// <summary>
    /// Écrit le rendu dans <paramref name="destination"/>. Le buffer n'est pas
    /// verrouillé : à l'appelant d'empêcher toute passe pendant l'écriture.
    /// Un fichier que le rendu refuse (audio, structure inconnue, montage
    /// vide) lève avant le premier octet écrit.
    /// </summary>
    /// <exception cref="AviFormatException">Structure AVI non prise en charge.</exception>
    /// <exception cref="InvalidOperationException">Le script supprime toutes les frames.</exception>
    public static Task WriteAsync(FileBuffer source, SequenceScript script, Stream destination, CancellationToken ct = default) =>
        WriteAsync(source, null, script, destination, ChunkSize, ReadAheadSize, ct);

    /// <summary>
    /// Écrit le rendu à partir d'une structure déjà relevée, sans relire les
    /// en-têtes ni l'index : mêmes octets que <see cref="WriteAsync(FileBuffer, SequenceScript, Stream, CancellationToken)"/>,
    /// tant que <paramref name="layout"/> vient de ce fichier.
    /// </summary>
    /// <inheritdoc cref="WriteAsync(FileBuffer, SequenceScript, Stream, CancellationToken)"/>
    public static Task WriteAsync(FileBuffer source, AviLayout layout, SequenceScript script, Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return WriteAsync(source, layout, script, destination, ChunkSize, ReadAheadSize, ct);
    }

    /// <param name="chunkSize">Taille des morceaux écrits : réglable pour que les tests fassent
    /// tomber correctifs et frames à cheval sur deux morceaux.</param>
    internal static Task WriteAsync(FileBuffer source, SequenceScript script, Stream destination, int chunkSize, CancellationToken ct) =>
        WriteAsync(source, null, script, destination, chunkSize, ReadAheadSize, ct);

    /// <param name="layout">La structure relevée à l'import ; null pour la relever ici, comme avant.</param>
    /// <param name="chunkSize">Taille des morceaux écrits.</param>
    /// <param name="readAhead">Taille des lectures de la source : réglable pour que les tests
    /// fassent tomber frames et correctifs au bord d'une lecture.</param>
    internal static async Task WriteAsync(
        FileBuffer source, AviLayout? layout, SequenceScript script, Stream destination, int chunkSize, int readAhead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(destination);

        var plan = Plan(source, layout ?? AviLayout.Read(source, frames: null), script);
        using var output = new PatchingWriter(destination, plan.Patches, chunkSize, readAhead);

        // tout ce qui précède "movi", tel quel aux correctifs près
        await output.CopyAsync(source, 0, plan.MoviStart, ct).ConfigureAwait(false);

        // le nouveau "LIST movi" : un chunk par frame de sortie
        await output.PutAsync("LIST", (uint)plan.MoviBodyLength, ct).ConfigureAwait(false);
        await output.PutAsync("movi", ct).ConfigureAwait(false);
        foreach (var frame in plan.Outputs)
        {
            await output.PutAsync("00dc", (uint)frame.Length, ct).ConfigureAwait(false);
            await output.CopyAsync(source, frame.PayloadStart, frame.Length, ct).ConfigureAwait(false);
            if (frame.Length % 2 != 0) await output.PutPadAsync(ct).ConfigureAwait(false);
        }
        if (plan.MoviBodyLength % 2 != 0) await output.PutPadAsync(ct).ConfigureAwait(false);

        // ce qu'il y avait entre l'ancien "movi" et l'ancien "idx1" (rare, mais générique plutôt que supposé vide)
        await output.CopyAsync(source, plan.BetweenStart, plan.BetweenLength, ct).ConfigureAwait(false);

        // le nouvel "idx1" : dwOffset relatif au FourCC "movi" lui-même, comme dans AviIndex
        long records = 16L * plan.Outputs.Count;
        await output.PutAsync("idx1", (uint)records, ct).ConfigureAwait(false);
        long chunkRelOffset = 4;
        foreach (var frame in plan.Outputs)
        {
            await output.PutRecordAsync(frame.IsKeyframe ? AviIndex.AviifKeyframe : 0u, (uint)chunkRelOffset, (uint)frame.Length, ct)
                .ConfigureAwait(false);
            chunkRelOffset += 8L + frame.Length + (frame.Length & 1);
        }
        if (records % 2 != 0) await output.PutPadAsync(ct).ConfigureAwait(false);

        // tout ce qui suivait l'ancien "idx1" (rare aussi)
        await output.CopyAsync(source, plan.TailStart, plan.TailLength, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Ce que le rendu écrit, et où : la même analyse et les mêmes refus que
    /// l'ancien rendu en mémoire, dans le même ordre, mais seulement des
    /// tailles et des offsets.
    /// </summary>
    private static RenderPlan Plan(FileBuffer source, AviLayout layout, SequenceScript script)
    {
        long length = source.Length;
        if (length != layout.Length)
            throw new ArgumentException("La structure relevée ne vient pas de ce fichier : la taille diffère.", nameof(layout));
        var frames = layout.Frames;

        // Une entrée par chunk de sortie : les frames collées y figurent à leur
        // place, celles qui sont supprimées n'y figurent pas.
        var outputs = MoshSequence.Expand(frames, script).Slots.Select(s => frames[s.Source]).ToList();
        if (outputs.Count == 0)
            throw new InvalidOperationException("Le script supprime toutes les frames : rien à rendre.");

        long moviBody = 4;
        foreach (var frame in outputs) moviBody += 8L + frame.Length + (frame.Length & 1);
        long moviChunk = 8 + moviBody + (moviBody & 1);
        long records = 16L * outputs.Count;
        long idx1Chunk = 8 + records + (records & 1);

        // les trois plages recopiées, avec les bornes qu'avaient leurs tranches data[a..b]
        long between = RangeLength(length, layout.MoviNextStart, layout.Idx1Start);
        long tail = RangeLength(length, layout.Idx1NextStart, length);
        long total = layout.MoviStart + moviChunk + between + idx1Chunk + tail;
        if (total - 8 > uint.MaxValue)
            throw new AviFormatException("Le rendu dépasserait 4 Gio, la taille maximale d'un AVI sans OpenDML.");

        // avih et le strh vidéo sont avant "movi", jamais déplacés : leurs
        // offsets dans la source restent valides dans le rendu
        var patches = new List<Patch>
        {
            new(layout.AvihDataStart + 16, (uint)outputs.Count),      // avih.dwTotalFrames
            new(layout.VideoStrhDataStart + 32, (uint)outputs.Count), // strh.dwLength
            new(4, (uint)(total - 8)),                                // taille RIFF globale
        };
        foreach (var patch in patches)
        {
            if (patch.Offset + 4 > total)
                throw new ArgumentOutOfRangeException(nameof(source), $"Correctif d'en-tête à l'offset {patch.Offset}, hors du rendu ({total} octets).");
        }

        return new RenderPlan(layout.MoviStart, outputs, moviBody, layout.MoviNextStart, between, layout.Idx1NextStart, tail, total, patches);
    }

    /// <summary>Longueur de <c>[start, end)</c>, refusée comme l'aurait fait la tranche <c>data[start..end]</c>.</summary>
    private static long RangeLength(long length, long start, long end)
    {
        if ((ulong)end > (ulong)length || (ulong)start > (ulong)end)
            throw new ArgumentOutOfRangeException(nameof(start), $"Plage [{start}, {end}) hors du fichier ({length} octets).");
        return end - start;
    }

    private sealed record RenderPlan(
        long MoviStart,
        IReadOnlyList<VideoFrame> Outputs,
        long MoviBodyLength,
        long BetweenStart,
        long BetweenLength,
        long TailStart,
        long TailLength,
        long TotalLength,
        IReadOnlyList<Patch> Patches);

    /// <summary>Un entier 32 bits à écrire en place, à un offset du rendu.</summary>
    private readonly record struct Patch(long Offset, uint Value);

    /// <summary>
    /// Écrit le rendu par morceaux, en appliquant les correctifs d'en-tête aux
    /// octets qu'ils recouvrent au moment où ils partent : dans l'ordre de la
    /// liste, le dernier l'emporte s'ils se chevauchent.
    /// </summary>
    private sealed class PatchingWriter(Stream destination, IReadOnlyList<Patch> patches, int chunkSize, int readAhead) : IDisposable
    {
        // au moins une entrée d'idx1, le plus long de ce qui s'écrit d'un bloc
        private readonly int _capacity = Math.Max(16, chunkSize);
        private byte[]? _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(16, chunkSize));
        private readonly byte[] _scratch = new byte[16];
        private int _count;
        private long _position;

        // la dernière lecture de la source, que les morceaux suivants reprennent
        private readonly int _readAhead = Math.Max(1, readAhead);
        private byte[]? _ahead;
        private long _aheadStart;
        private int _aheadCount;

        private byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(PatchingWriter));

        /// <summary>Recopie une plage de l'état courant de la source.</summary>
        public async ValueTask CopyAsync(FileBuffer source, long offset, long length, CancellationToken ct)
        {
            while (length > 0)
            {
                if (_count == _capacity) await FlushAsync(ct).ConfigureAwait(false);
                int n = (int)Math.Min(length, _capacity - _count);
                CopySource(source, offset, Buffer.AsSpan(_count, n));
                _count += n;
                offset += n;
                length -= n;
            }
        }

        /// <summary>Un FourCC.</summary>
        public ValueTask PutAsync(string fourCc, CancellationToken ct)
        {
            Encoding.ASCII.GetBytes(fourCc, _scratch);
            return PutScratchAsync(4, ct);
        }

        /// <summary>Un en-tête de chunk : FourCC et taille.</summary>
        public ValueTask PutAsync(string fourCc, uint size, CancellationToken ct)
        {
            Encoding.ASCII.GetBytes(fourCc, _scratch);
            BinaryPrimitives.WriteUInt32LittleEndian(_scratch.AsSpan(4), size);
            return PutScratchAsync(8, ct);
        }

        /// <summary>Une entrée d'idx1 : "00dc", drapeaux, offset relatif, taille.</summary>
        public ValueTask PutRecordAsync(uint flags, uint offset, uint size, CancellationToken ct)
        {
            Encoding.ASCII.GetBytes("00dc", _scratch);
            BinaryPrimitives.WriteUInt32LittleEndian(_scratch.AsSpan(4), flags);
            BinaryPrimitives.WriteUInt32LittleEndian(_scratch.AsSpan(8), offset);
            BinaryPrimitives.WriteUInt32LittleEndian(_scratch.AsSpan(12), size);
            return PutScratchAsync(16, ct);
        }

        /// <summary>L'octet de bourrage d'un chunk de taille impaire.</summary>
        public ValueTask PutPadAsync(CancellationToken ct)
        {
            _scratch[0] = 0;
            return PutScratchAsync(1, ct);
        }

        private async ValueTask PutScratchAsync(int count, CancellationToken ct)
        {
            if (_capacity - _count < count) await FlushAsync(ct).ConfigureAwait(false);
            _scratch.AsSpan(0, count).CopyTo(Buffer.AsSpan(_count));
            _count += count;
        }

        public async ValueTask FlushAsync(CancellationToken ct)
        {
            if (_count == 0) return;
            ApplyPatches(Buffer.AsSpan(0, _count));
            await destination.WriteAsync(Buffer.AsMemory(0, _count), ct).ConfigureAwait(false);
            _position += _count;
            _count = 0;
        }

        private void ApplyPatches(Span<byte> chunk)
        {
            Span<byte> value = stackalloc byte[4];
            foreach (var patch in patches)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(value, patch.Value);
                for (int k = 0; k < 4; k++)
                {
                    long at = patch.Offset + k - _position;
                    if (at >= 0 && at < chunk.Length) chunk[(int)at] = value[k];
                }
            }
        }

        /// <summary>
        /// Les octets de la source, servis par la dernière lecture quand elle
        /// les contient : les frames sont contiguës dans la source, une lecture
        /// d'1 Mio en sert des dizaines. Un morceau plus long se lit directement.
        /// Hors des méthodes async : un Span n'y survit pas à un await.
        /// </summary>
        private void CopySource(FileBuffer source, long offset, Span<byte> destination)
        {
            if (destination.Length >= _readAhead)
            {
                source.Current.Read(offset, destination);
                return;
            }
            if (_ahead is null || offset < _aheadStart || offset + destination.Length > _aheadStart + _aheadCount)
            {
                _ahead ??= ArrayPool<byte>.Shared.Rent(_readAhead);
                _aheadStart = offset;
                _aheadCount = (int)Math.Min(_readAhead, source.Length - offset);
                source.Current.Read(offset, _ahead.AsSpan(0, _aheadCount));
            }
            _ahead.AsSpan((int)(offset - _aheadStart), destination.Length).CopyTo(destination);
        }

        public void Dispose()
        {
            if (_ahead is not null) ArrayPool<byte>.Shared.Return(_ahead);
            _ahead = null;
            if (_buffer is null) return;
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;
        }
    }
}
