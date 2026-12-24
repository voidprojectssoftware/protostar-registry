using System.Buffers;
using System.Text;

namespace Protostar.Registry.Api.Sessions;

/// <summary>How a transcript's chunks are read as lines when a chunk may end in the middle of one (ADR 0024).</summary>
/// <remarks>
/// <para>
/// A chunk's lines are the whole lines that end in it: the line it completes, carried from the chunks before it, then every
/// line that starts and ends inside it. The unfinished line after its last newline is carried on to the chunk that ends it.
/// A chunk with no newline completes nothing and is read as no lines. Every reader that parses, indexes or redacts goes
/// through <see cref="Advance"/>, so the append path, reprocessing and every read see the same lines for the same chunk.
/// </para>
/// <para>
/// A line of up to <see cref="LineAssembler.MaxWholeLineBytes"/> is read whole, exactly as stored, as every line was when
/// chunks had to end at a newline. A longer one is read slimmed (<see cref="LineSlimmer"/>), so no reader ever holds a line of
/// hundreds of MB: the stored bytes are never changed, only what a parser or redactor is shown. Only a line carried across
/// chunks can be longer than that bound, since no chunk is longer than <see cref="Transcript.MaxChunkBytes"/>, so a line inside
/// one chunk is read straight from it.
/// </para>
/// </remarks>
public static class TranscriptLines
{
    /// <summary>The lines that end in <paramref name="content"/>, completing <paramref name="carried"/>; leaves the unfinished tail in <paramref name="carried"/>.</summary>
    /// <param name="carried">The unfinished line before <paramref name="content"/>, as read so far; empty when the chunk before ended at a newline.</param>
    /// <param name="content">The chunk's bytes.</param>
    /// <param name="scratch">Where a completed line is joined to the rest; cleared first when it is used.</param>
    /// <remarks>
    /// The returned lines are a slice of <paramref name="content"/> when nothing was carried, else of <paramref name="scratch"/>:
    /// valid until either is next changed.
    /// </remarks>
    public static ChunkLines Advance(LineAssembler carried, ReadOnlyMemory<byte> content, ArrayBufferWriter<byte> scratch)
    {
        var carriedBytes = carried.Bytes;
        var span = content.Span;
        var first = span.IndexOf((byte)'\n');
        if (first < 0)
        {
            carried.Add(span);
            return new ChunkLines(ReadOnlyMemory<byte>.Empty, carriedBytes, content.Length, Completes: false, TailBytes: carried.Bytes);
        }

        var last = span.LastIndexOf((byte)'\n');
        ReadOnlyMemory<byte> whole;
        if (carriedBytes == 0)
        {
            whole = content[..(last + 1)];
        }
        else
        {
            scratch.Clear();
            carried.Add(span[..first]);
            carried.WriteTo(scratch);
            carried.Reset();
            scratch.Write(span[first..(last + 1)]);
            whole = scratch.WrittenMemory;
        }

        carried.Add(span[(last + 1)..]);
        return new ChunkLines(whole, carriedBytes, content.Length, Completes: true, TailBytes: carried.Bytes);
    }

    /// <summary>Feeds bytes that come before the chunk being read into <paramref name="carried"/>, keeping only what follows their last newline.</summary>
    /// <remarks>
    /// For a reader that starts in the middle of a transcript: it feeds the stored range a chunk's
    /// <see cref="TranscriptChunk.CarriedBytes"/> name, which holds no newline, but a newline in it starts the line over rather
    /// than being taken into one.
    /// </remarks>
    public static void Carry(LineAssembler carried, ReadOnlySpan<byte> bytes)
    {
        var last = bytes.LastIndexOf((byte)'\n');
        if (last >= 0)
        {
            carried.Reset();
            bytes = bytes[(last + 1)..];
        }

        carried.Add(bytes);
    }
}

/// <summary>The whole lines one chunk ends, as <see cref="TranscriptLines.Advance"/> read them.</summary>
/// <param name="Whole">The lines, each ending in a newline, a long one slimmed; empty when the chunk completes no line.</param>
/// <param name="CarriedBytes">How many stored bytes before the chunk belonged to the line it continues.</param>
/// <param name="ContentLength">The chunk's length.</param>
/// <param name="Completes">Whether the chunk holds a newline, and so completes at least one line.</param>
/// <param name="TailBytes">How many bytes of the unfinished line after the chunk are carried on, counting the ones before it when it completes none.</param>
public sealed record ChunkLines(ReadOnlyMemory<byte> Whole, long CarriedBytes, int ContentLength, bool Completes, long TailBytes);

/// <summary>One unfinished line, built up from the pieces of it each chunk holds.</summary>
/// <remarks>
/// Holds the line whole up to <see cref="MaxWholeLineBytes"/>; past that it streams the line through a <see cref="LineSlimmer"/>,
/// so memory stays near that bound however long the line grows. Whether a line is slimmed depends only on its length, never on
/// how it was split into chunks, so every reader gets the same bytes for it. Not thread-safe.
/// </remarks>
public sealed class LineAssembler
{
    /// <summary>The longest line read whole: the chunk bound, so every line that fitted in one chunk reads as it always did.</summary>
    public const int MaxWholeLineBytes = Transcript.MaxChunkBytes;

    private readonly int _maxWholeLineBytes;
    private ArrayBufferWriter<byte> _whole = new();
    private LineSlimmer? _slim;

    public LineAssembler()
        : this(MaxWholeLineBytes)
    {
    }

    /// <summary>An assembler with a lower bound, for tests.</summary>
    internal LineAssembler(int maxWholeLineBytes) => _maxWholeLineBytes = maxWholeLineBytes;

    /// <summary>How many bytes of the line have been added, whatever is held of them.</summary>
    public long Bytes { get; private set; }

    /// <summary>Adds the next piece of the line, which holds no newline.</summary>
    public void Add(ReadOnlySpan<byte> piece)
    {
        if (piece.IsEmpty)
            return;

        Bytes += piece.Length;
        if (_slim is null && Bytes <= _maxWholeLineBytes)
        {
            _whole.Write(piece);
            return;
        }

        if (_slim is null)
        {
            _slim = new LineSlimmer(_maxWholeLineBytes);
            _slim.Write(_whole.WrittenSpan);
            _whole = new ArrayBufferWriter<byte>();
        }

        _slim.Write(piece);
    }

    /// <summary>Writes the line as read, whole or slimmed, without its newline.</summary>
    public void WriteTo(IBufferWriter<byte> destination)
    {
        if (_slim is null)
            destination.Write(_whole.WrittenSpan);
        else
            _slim.WriteTo(destination, Bytes);
    }

    /// <summary>Forgets the line, ready for the next.</summary>
    public void Reset()
    {
        Bytes = 0;
        _slim = null;
        if (_whole.Capacity > 1024 * 1024)
            _whole = new ArrayBufferWriter<byte>();
        else
            _whole.ResetWrittenCount();
    }
}

/// <summary>Reads a very long JSON line into a short one that keeps its structure and leaves out the bulk of its long strings.</summary>
/// <remarks>
/// <para>
/// A line too long to read whole is nearly always one JSON object holding one huge string: a base64 image, a large file read, a
/// tool's output. A parser wants the object's small fields (type, timestamp, cwd, the start of a prompt), and a redactor wants
/// what a reader is shown. So every string value or name longer than <see cref="KeptStringBytes"/> keeps its first bytes, cut
/// back to just after its last space, and then the marker <c>[protostar: N bytes left out]</c>; base64 and other text with no
/// space keeps only the marker. Cutting after a space never splits an escape or a UTF-8 character, and leaves no word cut short,
/// so a secret is kept whole or not at all. The result is valid JSON when the line was.
/// </para>
/// <para>
/// It works as a stream, a string's first bytes being all it holds of it, so memory is the output, at most the bound it is
/// given. A line whose output would pass that bound (a huge array of numbers, a line that is not JSON) becomes
/// <c>{"type":"protostar-line-left-out","bytes":N}</c>: still one JSON line, which parsers count and otherwise ignore.
/// </para>
/// </remarks>
public sealed class LineSlimmer
{
    /// <summary>The most of one string value kept, before the cut back to a space.</summary>
    public const int KeptStringBytes = 64 * 1024;

    private readonly int _maxOutputBytes;
    private readonly ArrayBufferWriter<byte> _output = new();
    private readonly byte[] _string = new byte[KeptStringBytes];
    private bool _inString;
    private bool _escape;
    private int _stringLength;
    private long _leftOut;
    private bool _overflowed;

    public LineSlimmer(int maxOutputBytes) => _maxOutputBytes = maxOutputBytes;

    /// <summary>Takes the next bytes of the line.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty && !_overflowed)
        {
            if (!_inString)
            {
                var quote = bytes.IndexOf((byte)'"');
                if (quote < 0)
                {
                    Emit(bytes);
                    return;
                }

                Emit(bytes[..(quote + 1)]);
                bytes = bytes[(quote + 1)..];
                _inString = true;
                _stringLength = 0;
                _leftOut = 0;
                continue;
            }

            if (_escape)
            {
                Keep(bytes[..1]);
                bytes = bytes[1..];
                _escape = false;
                continue;
            }

            var special = bytes.IndexOfAny((byte)'"', (byte)'\\');
            if (special < 0)
            {
                Keep(bytes);
                return;
            }

            Keep(bytes[..special]);
            if (bytes[special] == (byte)'\\')
            {
                Keep(bytes.Slice(special, 1));
                _escape = true;
            }
            else
            {
                CloseString();
                Emit("\""u8);
                _inString = false;
            }

            bytes = bytes[(special + 1)..];
        }
    }

    /// <summary>Writes the slimmed line, without its newline; <paramref name="lineBytes"/> is the line's real length, for the marker.</summary>
    public void WriteTo(IBufferWriter<byte> destination, long lineBytes)
    {
        if (_inString)
        {
            // A line that ends inside a string is not JSON; keep what was read of the string all the same.
            CloseString();
            _inString = false;
        }

        if (_overflowed)
            destination.Write(Encoding.ASCII.GetBytes($"{{\"type\":\"protostar-line-left-out\",\"bytes\":{lineBytes}}}"));
        else
            destination.Write(_output.WrittenSpan);
    }

    // Takes bytes of the open string: kept while the string is short, counted once it is past the bound.
    private void Keep(ReadOnlySpan<byte> bytes)
    {
        if (_leftOut > 0)
        {
            _leftOut += bytes.Length;
            return;
        }

        var room = KeptStringBytes - _stringLength;
        if (bytes.Length <= room)
        {
            bytes.CopyTo(_string.AsSpan(_stringLength));
            _stringLength += bytes.Length;
            return;
        }

        bytes[..room].CopyTo(_string.AsSpan(_stringLength));
        var cut = _string.AsSpan().LastIndexOf((byte)' ') + 1;
        _leftOut = KeptStringBytes - cut + (bytes.Length - room);
        _stringLength = cut;
    }

    private void CloseString()
    {
        Emit(_string.AsSpan(0, _stringLength));
        if (_leftOut > 0)
            Emit(Encoding.ASCII.GetBytes($"[protostar: {_leftOut} bytes left out]"));
        _stringLength = 0;
        _leftOut = 0;
        _escape = false;
    }

    private void Emit(ReadOnlySpan<byte> bytes)
    {
        if (_overflowed)
            return;
        if (_output.WrittenCount + (long)bytes.Length > _maxOutputBytes)
        {
            _overflowed = true;
            _output.Clear();
            return;
        }

        _output.Write(bytes);
    }
}
