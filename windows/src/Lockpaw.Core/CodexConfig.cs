using System.Collections.Immutable;
using System.Text;

namespace Lockpaw;

/// Top-level scan of a Codex config.toml, just far enough to find `notify` and the first table.
/// Anything it does not understand makes the file unreadable, and an unreadable file is never rewritten.
public static class CodexConfig
{
    public const string ChainSeparator = "--";

    public readonly record struct Notify(int Start, int End, ImmutableArray<string>? Argv);

    public readonly record struct Scan(Notify? Notify, int FirstTable);

    public static string Directory(IReadOnlyDictionary<string, string> environment, string home)
    {
        if (environment.TryGetValue("CODEX_HOME", out var dir) && !string.IsNullOrEmpty(dir))
            return ExpandHome(dir, home);
        return Path.Combine(home, ".codex");
    }

    public static string ExpandHome(string path, string home)
    {
        if (path == "~") return home;
        if (path.StartsWith("~/") || path.StartsWith("~\\"))
            return Path.Combine(home, path[2..]);
        return path;
    }

    public static Scan? ScanFile(string contents)
    {
        try
        {
            return new Scanner(contents).ScanTopLevel();
        }
        catch (Malformed)
        {
            return null;
        }
    }

    public static string NotifyLine(IReadOnlyList<string> argv) =>
        "notify = [" + string.Join(", ", argv.Select(Quoted)) + "]";

    public static string Quoted(string text)
    {
        var builder = new StringBuilder("\"");
        foreach (var scalar in text)
        {
            switch (scalar)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\t': builder.Append("\\t"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (scalar < 0x20 || scalar == 0x7F) builder.Append($"\\u{(int)scalar:X4}");
                    else builder.Append(scalar);
                    break;
            }
        }
        builder.Append('"');
        return builder.ToString();
    }

    public static bool IsLockpawNotify(IReadOnlyList<string> argv)
    {
        var own = TakeUntilSeparator(argv);
        return AgentHookConfig.IsLockpawPingCommand(string.Join(' ', own));
    }

    public static string[] ChainedCommand(IReadOnlyList<string> argv)
    {
        var separator = IndexOf(argv, ChainSeparator);
        if (separator < 0) return [];
        return argv.Skip(separator + 1).ToArray();
    }

    /// Splits `lockpaw ping ... -- <their command> <payload>`. The payload is copied onto Lockpaw's
    /// own arguments and left in place for the chained command.
    public static (string[] Own, string[] Chained) SplitChain(IReadOnlyList<string> arguments)
    {
        var separator = IndexOf(arguments, ChainSeparator);
        if (separator < 0) return (arguments.ToArray(), []);
        var own = arguments.Take(separator).ToList();
        var chained = arguments.Skip(separator + 1).ToArray();
        if (chained.Length >= 2 && chained[^1].StartsWith('{')) own.Add(chained[^1]);
        return (own.ToArray(), chained);
    }

    private static IReadOnlyList<string> TakeUntilSeparator(IReadOnlyList<string> argv)
    {
        var separator = IndexOf(argv, ChainSeparator);
        return separator < 0 ? argv : argv.Take(separator).ToArray();
    }

    private static int IndexOf(IReadOnlyList<string> values, string wanted)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] == wanted) return i;
        }
        return -1;
    }

    private sealed class Malformed : Exception;

    private abstract record Value
    {
        public sealed record Str(string Text) : Value;
        public sealed record Arr(List<Value> Items) : Value;
        public sealed record Other : Value
        {
            public static readonly Other Instance = new();
        }
    }

    private sealed class Scanner
    {
        private readonly string _chars;
        private int _i;

        public Scanner(string chars) => _chars = chars;

        private bool AtEnd => _i >= _chars.Length;
        private char? Current => AtEnd ? null : _chars[_i];

        public Scan ScanTopLevel()
        {
            Notify? notify = null;
            while (true)
            {
                SkipBlankLinesAndComments();
                var current = Current;
                if (current is null) return new Scan(notify, _chars.Length);
                if (current == '[') return new Scan(notify, LineStart(_i));

                var start = _i;
                var key = ReadKey();
                SkipSpaces();
                if (Current != '=') throw new Malformed();
                _i++;
                SkipSpaces();
                var value = ReadValue();
                var end = _i;
                SkipSpaces();
                if (Current == '#') SkipComment();
                if (!(AtEnd || (Current is char next && IsNewline(next)))) throw new Malformed();

                if (key.Count == 1 && key[0] == "notify")
                {
                    if (notify is not null) throw new Malformed();
                    notify = new Notify(start, end, Strings(value));
                }
            }
        }

        private static ImmutableArray<string>? Strings(Value value)
        {
            if (value is not Value.Arr array) return null;
            var result = ImmutableArray.CreateBuilder<string>(array.Items.Count);
            foreach (var item in array.Items)
            {
                if (item is not Value.Str text) return null;
                result.Add(text.Text);
            }
            return result.MoveToImmutable();
        }

        private int LineStart(int index)
        {
            var j = index;
            while (j > 0 && !IsNewline(_chars[j - 1])) j--;
            return j;
        }

        private void SkipSpaces()
        {
            while (Current is ' ' or '\t') _i++;
        }

        private void SkipComment()
        {
            while (Current is char c && !IsNewline(c)) _i++;
        }

        private void SkipBlankLinesAndComments()
        {
            while (Current is char c)
            {
                if (c is ' ' or '\t' || IsNewline(c)) _i++;
                else if (c == '#') SkipComment();
                else return;
            }
        }

        private List<string> ReadKey()
        {
            var parts = new List<string>();
            while (true)
            {
                SkipSpaces();
                if (Current is not char c) throw new Malformed();
                if (c is '"' or '\'')
                {
                    if (ReadString() is not Value.Str text || text.Text.Any(IsNewline)) throw new Malformed();
                    parts.Add(text.Text);
                }
                else
                {
                    var part = new StringBuilder();
                    while (Current is char key && IsKeyChar(key))
                    {
                        part.Append(key);
                        _i++;
                    }
                    if (part.Length == 0) throw new Malformed();
                    parts.Add(part.ToString());
                }
                SkipSpaces();
                if (Current != '.') return parts;
                _i++;
            }
        }

        private Value ReadValue()
        {
            if (Current is not char c) throw new Malformed();
            switch (c)
            {
                case '"' or '\'': return ReadString();
                case '[': return ReadArray();
                case '{':
                    SkipInlineTable();
                    return Value.Other.Instance;
                default:
                    var start = _i;
                    while (Current is char value && value is not (' ' or '\t' or ',' or ']' or '}' or '#') && !IsNewline(value))
                        _i++;
                    if (_i == start) throw new Malformed();
                    return Value.Other.Instance;
            }
        }

        private Value ReadArray()
        {
            _i++;
            var items = new List<Value>();
            while (true)
            {
                SkipBlankLinesAndComments();
                if (Current is not char c) throw new Malformed();
                if (c == ']')
                {
                    _i++;
                    return new Value.Arr(items);
                }
                items.Add(ReadValue());
                SkipBlankLinesAndComments();
                if (Current is not char next) throw new Malformed();
                if (next == ',') _i++;
                else if (next != ']') throw new Malformed();
            }
        }

        private void SkipInlineTable()
        {
            _i++;
            while (true)
            {
                SkipSpaces();
                if (Current is not char c || IsNewline(c)) throw new Malformed();
                if (c == '}')
                {
                    _i++;
                    return;
                }
                _ = ReadKey();
                SkipSpaces();
                if (Current != '=') throw new Malformed();
                _i++;
                SkipSpaces();
                _ = ReadValue();
                SkipSpaces();
                if (Current == ',') _i++;
                else if (Current != '}') throw new Malformed();
            }
        }

        private bool HasPrefix(string text)
        {
            if (_i + text.Length > _chars.Length) return false;
            return _chars.AsSpan(_i, text.Length).SequenceEqual(text);
        }

        private Value ReadString()
        {
            var quote = _chars[_i];
            var literal = quote == '\'';
            var triple = new string(quote, 3);
            if (HasPrefix(triple))
            {
                _i += 3;
                if (Current is char first && IsNewline(first)) _i++;
                var multiline = new StringBuilder();
                while (true)
                {
                    if (Current is not char c) throw new Malformed();
                    if (HasPrefix(triple))
                    {
                        _i += 3;
                        var extra = 0;
                        while (Current == quote && extra < 2)
                        {
                            multiline.Append(quote);
                            _i++;
                            extra++;
                        }
                        return new Value.Str(multiline.ToString());
                    }
                    if (!literal && c == '\\')
                    {
                        _i++;
                        var j = _i;
                        while (j < _chars.Length && _chars[j] is ' ' or '\t') j++;
                        if (j < _chars.Length && IsNewline(_chars[j]))
                        {
                            _i = j;
                            while (Current is char skipped && (skipped is ' ' or '\t' || IsNewline(skipped))) _i++;
                            continue;
                        }
                        multiline.Append(ReadEscape());
                        continue;
                    }
                    multiline.Append(c);
                    _i++;
                }
            }

            _i++;
            var basic = new StringBuilder();
            while (true)
            {
                if (Current is not char c || IsNewline(c)) throw new Malformed();
                _i++;
                if (c == quote) return new Value.Str(basic.ToString());
                if (!literal && c == '\\')
                {
                    basic.Append(ReadEscape());
                    continue;
                }
                basic.Append(c);
            }
        }

        private string ReadEscape()
        {
            if (Current is not char c) throw new Malformed();
            _i++;
            switch (c)
            {
                case 'b': return "\u0008";
                case 't': return "\t";
                case 'n': return "\n";
                case 'f': return "\u000C";
                case 'r': return "\r";
                case 'e': return "\u001B";
                case '"': return "\"";
                case '\\': return "\\";
                case 'u' or 'U' or 'x':
                    var count = c == 'u' ? 4 : c == 'U' ? 8 : 2;
                    if (_i + count > _chars.Length) throw new Malformed();
                    var hex = _chars.Substring(_i, count);
                    if (!uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var scalar))
                        throw new Malformed();
                    if (scalar > 0x10FFFF || (scalar >= 0xD800 && scalar <= 0xDFFF)) throw new Malformed();
                    _i += count;
                    return char.ConvertFromUtf32((int)scalar);
                default:
                    throw new Malformed();
            }
        }

        private static bool IsNewline(char c) =>
            c is '\n' or '\r' or '\u000B' or '\u000C' or '\u0085' or '\u2028' or '\u2029';

        private static bool IsKeyChar(char c) => c < 128 && (char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }
}
