using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace coppercli.Core.Communication
{
    /// <summary>
    /// Reads the lines a machine sends without holding more than <c>limit + 1</c> characters of
    /// any one. A longer line is returned cut to that length, so the caller can tell it was too
    /// long, and the rest of it is read and discarded. Lines end as
    /// <see cref="TextReader.ReadLine"/> ends them: at "\n", "\r" or "\r\n".
    /// Only one read may be outstanding at a time.
    /// </summary>
    internal sealed class BoundedLineReader
    {
        private const int ChunkSize = 256;

        private readonly TextReader _reader;
        private readonly int _limit;
        private readonly char[] _chunk = new char[ChunkSize];
        private readonly StringBuilder _line = new StringBuilder();
        private int _next;
        private int _end;
        private bool _afterCarriageReturn;

        public BoundedLineReader(TextReader reader, int limit)
        {
            if (limit < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(limit));
            }

            _reader = reader;
            _limit = limit;
        }

        /// <returns>The next line without its ending, or null once the stream has ended.</returns>
        public async Task<string> ReadLineAsync()
        {
            _line.Clear();

            while (true)
            {
                if (_next == _end)
                {
                    _end = await _reader.ReadAsync(_chunk, 0, _chunk.Length).ConfigureAwait(false);
                    _next = 0;

                    if (_end == 0)
                    {
                        return _line.Length > 0 ? _line.ToString() : null;
                    }
                }

                char c = _chunk[_next++];

                // The "\n" of a "\r\n" belongs to the line the "\r" ended.
                if (_afterCarriageReturn)
                {
                    _afterCarriageReturn = false;
                    if (c == '\n')
                    {
                        continue;
                    }
                }

                if (c == '\r' || c == '\n')
                {
                    _afterCarriageReturn = c == '\r';
                    return _line.ToString();
                }

                if (_line.Length <= _limit)
                {
                    _line.Append(c);
                }
            }
        }
    }
}
