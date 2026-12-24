using System.Buffers;
using System.Net;
using System.Text;

namespace MyCapture.Core.Pin;

public static partial class PinMarkdownReader
{
    private static readonly SearchValues<char> InlineMarks = SearchValues.Create("\\`*_~[]!<&:");
    private static readonly SearchValues<char> AddressEnds = SearchValues.Create(" \t\r\n\u00A0\u3000<>\"`*[]|\\");
    private static readonly SearchValues<char> WordEnds = SearchValues.Create(" \t\r\n\u00A0\u3000<>\"`|");
    private static readonly SearchValues<char> NameCharacters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");
    private const int MaxNestedParentheses = 32;
    private const int MaxEntityLength = 32;
    private const int MaxComparedPieces = 64;

    /// <summary>The text of a paragraph, a heading or a cell with its looks.</summary>
    private static List<PinMarkdownRun> Runs(ReadOnlySpan<char> text) => text.IsEmpty ? []
        : text.IndexOfAny(InlineMarks) < 0 ? [new PinMarkdownRun(text.ToString())]
        : new InlineReader(text.ToString()).Read();

    /// <summary>
    /// The marks inside a text: CommonMark's rules, where a letter of a Korean, Chinese or Japanese word next to a mark
    /// counts as a space does. **"인용"**은 is bold, although no space follows it.
    /// </summary>
    private sealed class InlineReader(string text)
    {
        /// <summary>A part of the text with one look, or a run of marks that may turn out to be text.</summary>
        private sealed class Piece
        {
            internal string Text = "";
            internal PinRichTextStyle Style;
            internal bool IsLink;

            // Of a run of marks: how many are left and how many there were.
            internal char Mark;
            internal int Count, Length;
            internal bool Opens, Closes, FollowsSlash, PrecedesSlash;
            internal int Previous = -1, Next = -1;

            // How many more spans of each look begin at this piece than end.
            internal int Bold, Italic, Strikethrough, Link;
        }

        /// <param name="LastMark">The run of marks before the bracket.</param>
        private readonly record struct Bracket(int Piece, bool IsImage, int LastMark, bool FollowsName);

        private readonly List<Piece> _pieces = [];
        private readonly StringBuilder _plain = new();
        private readonly List<Bracket> _brackets = [];
        // The pieces with the address of a link.
        private readonly Stack<int> _addresses = [];
        private int _firstMark = -1, _lastMark = -1;
        // A bracket before a finished link starts none: a link holds no other.
        private int _closedBrackets;
        private Dictionary<int, int>? _lastCodeMarks;
        private bool _hasNoCommentEnd;

        internal List<PinMarkdownRun> Read()
        {
            for (int at = 0; at < text.Length;)
            {
                int plain = text.AsSpan(at).IndexOfAny(InlineMarks);
                if (plain < 0) plain = text.Length - at;
                _plain.Append(text, at, plain);
                at += plain;
                if (at < text.Length) at = ReadMark(at);
            }
            // A break at the end breaks nothing.
            while (_plain.Length > 0 && _plain[^1] == '\n') _plain.Length--;
            Flush();
            Pair(-1);
            return Shown();
        }

        /// <summary>Reads what begins at a mark and returns where it ends.</summary>
        private int ReadMark(int at) => text[at] switch
        {
            '\\' => ReadBackslash(at),
            '`' => ReadCode(at),
            '*' or '_' or '~' => ReadEmphasis(at),
            '[' => Open(at, 1),
            '!' when At(at + 1) == '[' => Open(at, 2),
            ']' => Close(at),
            '<' => ReadTag(at),
            '&' => ReadEntity(at),
            ':' => ReadAddress(at),
            _ => Keep(at, 1),
        };

        private char At(int index) => index >= 0 && index < text.Length ? text[index] : '\0';

        private int Keep(int at, int length)
        {
            _plain.Append(text, at, length);
            return at + length;
        }

        private void Flush()
        {
            if (_plain.Length == 0) return;
            _pieces.Add(new Piece { Text = _plain.ToString() });
            _plain.Clear();
        }

        private int LengthOfRun(int at)
        {
            int length = text.AsSpan(at).IndexOfAnyExcept(text[at]);
            return length < 0 ? text.Length - at : length;
        }

        private int ReadBackslash(int at)
        {
            char next = At(at + 1);
            // Before a letter it escapes nothing: the word is a path, a pattern or a formula and keeps its characters.
            if (char.IsLetterOrDigit(next) || StartsPath(at, next)) return Keep(at, WithoutPunctuation(at + 1, WordEnd(at + 1)) - at);
            if (!IsAsciiPunctuation(next)) return Keep(at, 1);
            _plain.Append(next);
            return at + 2;
        }

        /// <summary>
        /// Whether a path goes on with a backslash that would hide the character after it: C:\.ssh, ..\_build or \\server\share.
        /// A path with each backslash written twice, as Markdown asks for, is none.
        /// </summary>
        private bool StartsPath(int at, char next)
        {
            if (next == '\\') return (StartsWord(at) || At(at - 1) == '*') && char.IsLetterOrDigit(At(at + 2)) && HasSingleBackslash(at + 2);
            if (next is not ('.' or '_' or '$')) return false;
            return At(at - 1) switch
            {
                ':' => char.IsAsciiLetter(At(at - 2)) && !char.IsLetterOrDigit(At(at - 3)),
                '~' => StartsWord(at - 1),
                '.' => StartsWord(at - 1) || (At(at - 2) == '.' && StartsWord(at - 2)),
                '%' => text.AsSpan(0, at - 1) is var name && name.LastIndexOfAnyExcept(NameCharacters) is >= 0 and var variable && name[variable] == '%',
                _ => false,
            };
        }

        private bool StartsWord(int at) => IsSpace(At(at - 1)) || At(at - 1) is '(' or '[' or '"' or '\'' or '=' or ',';

        private bool HasSingleBackslash(int at)
        {
            for (; at < text.Length && !WordEnds.Contains(text[at]); at++)
                if (text[at] == '\\') return At(at + 1) != '\\';
            return false;
        }

        /// <summary>The end of a word with a backslash, or of the words of a path: C:\Users\Jane Doe\.ssh</summary>
        private int WordEnd(int at)
        {
            for (; at < text.Length; at++)
            {
                if (text[at] == ' ' ? !char.IsLetterOrDigit(At(at + 1)) || !HasSingleBackslash(at + 1)
                    : WordEnds.Contains(text[at]) || (text[at] == '*' && text[at - 1] != '\\') || (text[at] == ']' && At(at + 1) == '(')) break;
            }
            return at;
        }

        /// <summary>The end of an address or a path without the punctuation of the sentence around it.</summary>
        private int WithoutPunctuation(int start, int end)
        {
            int unopened = text.AsSpan(start, end - start).Count(')') - text.AsSpan(start, end - start).Count('(');
            for (; end > start; end--)
            {
                char last = text[end - 1];
                if (last == ')' ? unopened-- <= 0 : last is not ('?' or '!' or '.' or ',' or ':' or ';' or '\'' or '_' or '~')) break;
            }
            return end;
        }

        private int ReadCode(int at)
        {
            int length = LengthOfRun(at), start = at + length;
            if (_lastCodeMarks is null)
            {
                _lastCodeMarks = [];
                for (int run = at; run < text.Length && text.IndexOf('`', run) is >= 0 and var next; run = next + LengthOfRun(next)) _lastCodeMarks[LengthOfRun(next)] = next;
            }
            if (!_lastCodeMarks.TryGetValue(length, out int last) || last < start) return Keep(at, length);
            int end = start;
            while (LengthOfRun(end = text.IndexOf('`', end)) != length) end += LengthOfRun(end);
            string code = text[start..end].Replace('\n', ' ');
            // One space on each side only keeps a mark in the code apart from the ones around it.
            if (code is [' ', _, .., ' '] && !string.IsNullOrWhiteSpace(code)) code = code[1..^1];
            Flush();
            _pieces.Add(new Piece { Text = code, Style = PinRichTextStyle.Monospace });
            return end + length;
        }

        private int ReadEmphasis(int at)
        {
            char mark = text[at], before = At(at - 1);
            int length = LengthOfRun(at);
            char after = At(at + length);
            if (mark == '~' && length != 2) return Keep(at, length);
            if (mark == '_' && length == 2 && !char.IsLetterOrDigit(before) && NameEnd(at) is > 0 and var end) return Keep(at, end - at);
            bool opens = !IsSpace(after) && (!IsPunctuation(after) || IsSpace(before) || IsPunctuation(before) || IsCjk(before));
            bool closes = !IsSpace(before) && (!IsPunctuation(before) || IsSpace(after) || IsPunctuation(after) || IsCjk(after));
            if (mark == '_')
            {
                // snake_case and 파일_이름
                (opens, closes) = (opens && (!closes || IsPunctuation(before)),
                    closes && (!opens || IsPunctuation(after) || (IsCjk(after) && !char.IsAsciiLetterOrDigit(before) && !IsInName(at + length))));
            }
            else if (mark == '*' && length == 1)
            {
                // 2*3*4, 가로*세로*높이, *.cs and src/*
                if ((char.IsLetterOrDigit(before) && char.IsLetterOrDigit(after)) || after == '.') opens = false;
                if (before is '/' or '\\') opens = closes = false;
            }
            else if (mark == '*')
            {
                // 2**3**2 and src/**/bin
                if ((char.IsAsciiLetterOrDigit(before) && char.IsAsciiLetterOrDigit(after)) || (before == '/' && after == '/')) opens = false;
                if (before == '/' && after == '/') closes = false;
                // **설명:**API
                if (before is ':' or '.' or '!' or '?' or ')' or '"' or '\u201D' && char.IsAsciiLetterOrDigit(after)) closes = true;
            }
            if (!opens && !closes) return Keep(at, length);
            Flush();
            if (_lastMark < 0) _firstMark = _pieces.Count;
            else _pieces[_lastMark].Next = _pieces.Count;
            _pieces.Add(new Piece
            {
                Mark = mark, Count = length, Length = length, Opens = opens, Closes = closes, Previous = _lastMark,
                FollowsSlash = before == '/', PrecedesSlash = after == '/',
            });
            _lastMark = _pieces.Count - 1;
            return at + length;
        }

        /// <summary>Whether another underscore follows in the same word.</summary>
        private bool IsInName(int at)
        {
            while (char.IsLetterOrDigit(At(at))) at++;
            return At(at) == '_';
        }

        /// <summary>The end of a name between two underscores on each side, as __init__ and __FILE__, which is no bold text.</summary>
        private int NameEnd(int at)
        {
            int end = at + 2;
            if (!char.IsAsciiLetter(At(end))) return -1;
            bool isUpper = char.IsAsciiLetterUpper(text[end]);
            while (At(end) is var letter && (letter == '_' || char.IsAsciiDigit(letter) || (isUpper ? char.IsAsciiLetterUpper(letter) : char.IsAsciiLetterLower(letter)))) end++;
            return text[end - 1] == '_' && text[end - 2] == '_' && !char.IsAsciiLetterOrDigit(At(end)) ? end : -1;
        }

        private int Open(int at, int length)
        {
            char before = At(at - 1);
            Flush();
            _brackets.Add(new Bracket(_pieces.Count, length == 2, _lastMark, length == 1 && (char.IsAsciiLetterOrDigit(before) || before is '_' or ')' or ']')));
            _pieces.Add(new Piece { Text = text.Substring(at, length) });
            return at + length;
        }

        private int Close(int at)
        {
            if (_brackets.Count == 0) return Keep(at, 1);
            int index = _brackets.Count - 1;
            Bracket open = _brackets[index];
            _brackets.RemoveAt(index);
            bool isOpen = open.IsImage || index >= _closedBrackets;
            _closedBrackets = Math.Min(_closedBrackets, index);
            if (!isOpen || !ReadDestination(at + 1, out string address, out int end) || !IsAddress(address, open)) return Keep(at, 1);
            Flush();
            Pair(open.LastMark);
            _pieces[open.Piece].Text = "";
            // A picture in a link is only its description.
            while (_addresses.TryPeek(out int inner) && inner > open.Piece) _pieces[_addresses.Pop()].Text = "";
            string name = NameAfter(open.Piece, address.Length);
            _addresses.Push(_pieces.Count);
            _pieces[open.Piece].Link++;
            _pieces.Add(new Piece { Text = name.Length == 0 ? address : SaysAddress(name, address) ? "" : " (" + address + ")", IsLink = true, Link = -1 });
            if (!open.IsImage) _closedBrackets = index;
            return end;
        }

        /// <summary>Reads (address "title") with its parentheses.</summary>
        private bool ReadDestination(int at, out string address, out int end)
        {
            (address, end) = ("", at);
            if (At(at) != '(') return false;
            int start = PastSpace(at + 1), stop = start, nested = 0;
            if (At(start) == '<')
            {
                stop = ++start;
                while (stop < text.Length && text[stop] is not ('>' or '<' or '\n')) stop += text[stop] == '\\' ? 2 : 1;
                if (At(stop) != '>') return false;
                at = stop + 1;
            }
            else
            {
                for (; stop < text.Length && !IsSpace(text[stop]); stop++)
                {
                    if (text[stop] == '\\' && IsAsciiPunctuation(At(stop + 1))) stop++;
                    else if (text[stop] == '(' && ++nested > MaxNestedParentheses) return false;
                    else if (text[stop] == ')' && nested-- == 0) break;
                }
                if (nested > 0) return false;
                at = stop;
            }
            int next = PastSpace(at);
            if (next > at && At(next) is '"' or '\'' or '(')
            {
                char quote = text[next] == '(' ? ')' : text[next];
                next++;
                while (next < text.Length && text[next] != quote)
                {
                    if (quote == ')' && text[next] == '(') return false;
                    next += text[next] == '\\' ? 2 : 1;
                }
                next = PastSpace(next + 1);
            }
            if (At(next) != ')') return false;
            address = PlainText(text[start..stop]);
            end = next + 1;
            return true;
        }

        private int PastSpace(int at)
        {
            while (at < text.Length && IsSpace(text[at])) at++;
            return at;
        }

        /// <summary>Whether the parentheses hold an address: handlers[type](event) and [선택](필수) are no links.</summary>
        private static bool IsAddress(string address, Bracket open) => open.IsImage || address.AsSpan().ContainsAny("/#:")
            || (!open.FollowsName && (Ascii.IsValid(address) || address.AsSpan().ContainsAny(".?%")));

        /// <summary>The name of a link, as far as it can be the same as its address.</summary>
        private string NameAfter(int piece, int length)
        {
            var name = new StringBuilder();
            int end = Math.Min(_pieces.Count, piece + MaxComparedPieces);
            while (++piece < end && name.Length <= length) name.Append(TextOf(_pieces[piece]));
            return name.ToString();
        }

        /// <summary>Whether nothing is to be said about where a link goes: its name does, or it goes to another part of the text.</summary>
        private static bool SaysAddress(string name, string address)
        {
            if (address.Length == 0 || address[0] == '#') return true;
            ReadOnlySpan<char> place = address.AsSpan().TrimEnd('/'), said = name.AsSpan().TrimEnd('/');
            if (said.Equals(place, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string scheme in (ReadOnlySpan<string>)["https://", "http://", "mailto:"])
                if (place.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return said.Equals(place[scheme.Length..], StringComparison.OrdinalIgnoreCase);
            return false;
        }

        private int ReadTag(int at)
        {
            ReadOnlySpan<char> rest = text.AsSpan(at);
            if (rest.StartsWith("<!--"))
            {
                int close = _hasNoCommentEnd ? -1 : text.IndexOf("-->", at + 4, StringComparison.Ordinal);
                _hasNoCommentEnd |= close < 0;
                return close < 0 ? Keep(at, 4) : close + 3;
            }
            int end = rest[1..].IndexOfAny("<> \t\n") + 1;
            if (rest.StartsWith("<br", StringComparison.OrdinalIgnoreCase) && rest[3..].TrimStart(" /") is ['>', ..])
            {
                while (_plain.Length > 0 && _plain[^1] == ' ') _plain.Length--;
                _plain.Append('\n');
                end = at + rest.IndexOf('>') + 1;
                while (At(end) is ' ' or '\t') end++;
                return At(end) == '\n' ? end + 1 : end;
            }
            if (end == 0 || rest[end] != '>' || !HasScheme(rest[1..end])) return Keep(at, 1);
            Flush();
            _pieces.Add(new Piece { Text = rest[1..end].ToString(), IsLink = true });
            return at + end + 1;
        }

        private static bool HasScheme(ReadOnlySpan<char> address)
        {
            foreach (string scheme in (ReadOnlySpan<string>)["https://", "http://", "ftp://", "file://", "mailto:"])
                if (address.Length > scheme.Length && address.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private int ReadEntity(int at)
        {
            int length = text.AsSpan(at, Math.Min(MaxEntityLength, text.Length - at)).IndexOf(';') + 1;
            if (length < 3 || Decoded(text.Substring(at, length)) is not { } character) return Keep(at, 1);
            _plain.Append(character);
            return at + length;
        }

        private static string? Decoded(string entity)
        {
            if (entity.AsSpan(1, entity.Length - 2).ContainsAnyExcept(NameCharacters) && entity[1] != '#') return null;
            string decoded = WebUtility.HtmlDecode(entity);
            return decoded == entity ? null : decoded.AsSpan().ContainsAnyInRange('\0', '\u001F') ? " " : decoded;
        }

        /// <summary>Keeps an address as it is: https://example.com/__a__/*b* has no bold or slanted parts.</summary>
        private int ReadAddress(int at)
        {
            if (At(at + 1) != '/' || At(at + 2) != '/' || !char.IsAsciiLetterOrDigit(At(at - 1))) return Keep(at, 1);
            int start = at + 3, length = text.AsSpan(start).IndexOfAny(AddressEnds);
            int end = WithoutPunctuation(start, length < 0 ? text.Length : start + length);
            _plain.Append(WebUtility.HtmlDecode(text[at..end]));
            return end;
        }

        /// <summary>The text without its escapes and entities.</summary>
        private static string PlainText(string text)
        {
            if (!text.AsSpan().ContainsAny('\\', '&')) return text;
            var plain = new StringBuilder(text.Length);
            for (int index = 0; index < text.Length; index++)
            {
                if (text[index] == '\\' && index + 1 < text.Length && IsAsciiPunctuation(text[index + 1])) index++;
                plain.Append(text[index]);
            }
            return WebUtility.HtmlDecode(plain.ToString());
        }

        /// <summary>
        /// Pairs the marks after the one at <paramref name="bottom"/>, as CommonMark describes it. The ones without a
        /// partner stay in the text.
        /// </summary>
        private void Pair(int bottom)
        {
            // Below these places no mark opens what one of the same kind closes, so each is looked at once.
            Span<int> searched = stackalloc int[36];
            searched.Fill(bottom);
            int closing = bottom < 0 ? _firstMark : _pieces[bottom].Next;
            while (closing >= 0)
            {
                Piece closer = _pieces[closing];
                int next = closer.Next;
                if (closer.Closes)
                {
                    ref int limit = ref searched[((closer.Mark == '*' ? 0 : closer.Mark == '_' ? 1 : 2) * 12) + ((closer.Length % 3) * 4) + (closer.Opens ? 2 : 0) + (closer.FollowsSlash ? 1 : 0)];
                    int opening = closer.Previous;
                    while (opening > limit && !IsPair(_pieces[opening], closer)) opening = _pieces[opening].Previous;
                    if (opening > limit)
                    {
                        Join(opening, closing);
                        if (closer.Count > 0) next = closing;
                    }
                    else
                    {
                        limit = Math.Max(bottom, closer.Previous);
                        if (!closer.Opens) Remove(closing);
                    }
                }
                closing = next;
            }
            _lastMark = bottom;
            if (bottom < 0) _firstMark = -1;
            else _pieces[bottom].Next = -1;
        }

        private static bool IsPair(Piece opener, Piece closer) => opener.Opens && opener.Mark == closer.Mark
            && ((!opener.Closes && !closer.Opens) || (opener.Length + closer.Length) % 3 != 0 || (opener.Length % 3 == 0 && closer.Length % 3 == 0))
            // **/bin/** is a pattern.
            && !(opener.PrecedesSlash && closer.FollowsSlash);

        /// <summary>Gives the text between two runs of marks its look and takes the marks for it away.</summary>
        private void Join(int opening, int closing)
        {
            Piece opener = _pieces[opening], closer = _pieces[closing];
            int used = Math.Min(2, Math.Min(opener.Count, closer.Count));
            if (opener.Mark == '~') { _pieces[opening + 1].Strikethrough++; closer.Strikethrough--; }
            else if (used == 2) { _pieces[opening + 1].Bold++; closer.Bold--; }
            else { _pieces[opening + 1].Italic++; closer.Italic--; }
            // The marks between them have no partner.
            opener.Next = closing;
            closer.Previous = opening;
            opener.Count -= used;
            closer.Count -= used;
            if (opener.Count == 0) Remove(opening);
            if (closer.Count == 0) Remove(closing);
        }

        private void Remove(int mark)
        {
            Piece piece = _pieces[mark];
            if (piece.Previous >= 0) _pieces[piece.Previous].Next = piece.Next;
            else _firstMark = piece.Next;
            if (piece.Next >= 0) _pieces[piece.Next].Previous = piece.Previous;
        }

        private static string TextOf(Piece piece) => piece.Mark == '\0' ? piece.Text : piece.Count == 0 ? "" : new string(piece.Mark, piece.Count);

        private List<PinMarkdownRun> Shown()
        {
            var runs = new List<PinMarkdownRun>();
            var last = new PinMarkdownRun("");
            int bold = 0, italic = 0, strikethrough = 0, link = 0;
            foreach (Piece piece in _pieces)
            {
                (bold, italic, strikethrough, link) = (bold + piece.Bold, italic + piece.Italic, strikethrough + piece.Strikethrough, link + piece.Link);
                string shown = TextOf(piece);
                if (shown.Length == 0) continue;
                var look = new PinMarkdownRun("", piece.Style | (bold > 0 ? PinRichTextStyle.Bold : 0) | (italic > 0 ? PinRichTextStyle.Italic : 0)
                    | (strikethrough > 0 ? PinRichTextStyle.Strikethrough : 0), piece.IsLink || link > 0);
                if (look != last) End();
                last = look;
                _plain.Append(shown);
            }
            End();
            return runs;

            void End()
            {
                if (_plain.Length > 0) runs.Add(last with { Text = _plain.ToString() });
                _plain.Clear();
            }
        }

        private static bool IsSpace(char character) => character == '\0' || char.IsWhiteSpace(character);

        private static bool IsAsciiPunctuation(char character) => char.IsAscii(character) && (char.IsPunctuation(character) || char.IsSymbol(character));

        private static bool IsPunctuation(char character) => (char.IsPunctuation(character) || char.IsSymbol(character)) && !IsCjk(character);

        /// <summary>Korean, Chinese and Japanese letters with the punctuation of their own.</summary>
        private static bool IsCjk(char character) => character is (>= '\u1100' and <= '\u11FF') or (>= '\u2E80' and <= '\uD7FF') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFFEF');
    }
}
