using System.Text;

namespace McpToolContractTests;

/// <summary>
/// Keeps a bounded amount of a child process's stderr: the first <see cref="HeadCapacity"/> characters
/// and the most recent <see cref="TailCapacity"/> characters. Everything in between is dropped, so the
/// start-up output and the final crash message both survive a chatty server.
/// </summary>
internal sealed class StderrCapture
{
    private const int HeadCapacity = 16 * 1024;
    private const int TailCapacity = 48 * 1024;

    private readonly object _gate = new();
    private readonly StringBuilder _head = new();
    private readonly char[] _ring = new char[TailCapacity];
    private int _ringNext;
    private int _ringCount;
    private long _totalChars;

    /// <summary>Appends one line of output and a terminating newline. Safe to call from multiple threads.</summary>
    /// <param name="line">The line without its newline.</param>
    public void Append(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        lock (_gate)
        {
            Write(line.AsSpan());
            Write("\n".AsSpan());
        }
    }

    /// <summary>
    /// Returns the captured text. When characters were dropped, a line such as
    /// <c>... [N characters omitted] ...</c> separates the head from the tail.
    /// </summary>
    /// <returns>The head, the omission marker if any, and the tail.</returns>
    public override string ToString()
    {
        lock (_gate)
        {
            var head = _head.ToString();
            var tail = ReadRing();
            var omitted = _totalChars - head.Length - tail.Length;
            return omitted == 0
                ? head + tail
                : head + $"\n... [{omitted} characters omitted] ...\n" + tail;
        }
    }

    private void Write(ReadOnlySpan<char> text)
    {
        _totalChars += text.Length;
        if (_head.Length < HeadCapacity)
        {
            var take = Math.Min(HeadCapacity - _head.Length, text.Length);
            _head.Append(text[..take]);
            text = text[take..];
        }

        while (!text.IsEmpty)
        {
            var count = Math.Min(text.Length, TailCapacity - _ringNext);
            text[..count].CopyTo(_ring.AsSpan(_ringNext));
            _ringNext = (_ringNext + count) % TailCapacity;
            _ringCount = Math.Min(TailCapacity, _ringCount + count);
            text = text[count..];
        }
    }

    private string ReadRing()
    {
        var start = (_ringNext - _ringCount + TailCapacity) % TailCapacity;
        var firstPart = Math.Min(_ringCount, TailCapacity - start);
        var result = new string(_ring, start, firstPart);
        return firstPart == _ringCount
            ? result
            : result + new string(_ring, 0, _ringCount - firstPart);
    }
}
