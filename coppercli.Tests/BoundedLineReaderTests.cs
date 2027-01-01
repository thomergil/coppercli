using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using coppercli.Core.Communication;

namespace coppercli.Tests
{
    /// <summary>
    /// The reader replaces StreamReader.ReadLine on the machine's connection, so it must end
    /// lines the way that did, and never hold more of one than the caller can parse quickly.
    /// </summary>
    public class BoundedLineReaderTests
    {
        private const int Limit = 8;

        /// <summary>Hands out one character per read, so every line ending falls across reads.</summary>
        private sealed class OneCharAtATime : TextReader
        {
            private readonly string _text;
            private int _next;

            public OneCharAtATime(string text) => _text = text;

            public override Task<int> ReadAsync(char[] buffer, int index, int count)
            {
                if (_next == _text.Length)
                {
                    return Task.FromResult(0);
                }

                buffer[index] = _text[_next++];
                return Task.FromResult(1);
            }
        }

        private static async Task<List<string>> ReadAll(TextReader source, int limit = Limit)
        {
            var reader = new BoundedLineReader(source, limit);
            var lines = new List<string>();
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                lines.Add(line);
            }

            // Past the end it keeps answering null.
            Assert.Null(await reader.ReadLineAsync());
            return lines;
        }

        public static TheoryData<string, string[]> Endings => new()
        {
            { "ok\r\n<Idle>\r\n", new[] { "ok", "<Idle>" } },
            { "ok\n\nok\n", new[] { "ok", "", "ok" } },
            { "a\rb\r\n\r\nc", new[] { "a", "b", "", "c" } },
            { "", new string[0] },
            { "\r\n", new[] { "" } },
        };

        [Theory]
        [MemberData(nameof(Endings))]
        public async Task Lines_EndAsStreamReaderEndsThem(string text, string[] expected)
        {
            Assert.Equal(expected, await ReadAll(new StringReader(text)));
            Assert.Equal(expected, await ReadAll(new OneCharAtATime(text)));

            var reference = new List<string>();
            using var streamReader = new StringReader(text);
            string? line;
            while ((line = streamReader.ReadLine()) != null)
            {
                reference.Add(line);
            }
            Assert.Equal(reference, expected);
        }

        [Fact]
        public async Task ALongLine_IsCutToOnePastTheLimit_AndTheNextLineIsWhole()
        {
            string longLine = new string('a', Limit * 100);

            var lines = await ReadAll(new StringReader(longLine + "\r\nok\r\n"));

            Assert.Equal(new[] { longLine.Substring(0, Limit + 1), "ok" }, lines);
        }

        [Fact]
        public async Task ALineAtTheLimit_IsWhole()
        {
            string atLimit = new string('a', Limit);

            Assert.Equal(new[] { atLimit }, await ReadAll(new OneCharAtATime(atLimit + "\n")));
        }

        [Fact]
        public async Task ALongLineTheStreamEndsIn_IsCutToo()
        {
            var lines = await ReadAll(new StringReader(new string('a', Limit * 100)));

            Assert.Equal(new[] { new string('a', Limit + 1) }, lines);
        }
    }
}
