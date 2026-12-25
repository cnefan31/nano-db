using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PicoDB
{
    /// <summary>
    /// issue #1: rewrites a tier-2 field path written with C# property names (for example "$.OwnerType") to the
    /// BSON path the generator actually wrote ("$.owner_type"). Exact lookup only - a path that is not in the
    /// generated map is left untouched, so an unknown name still simply matches nothing, exactly as before.
    /// Map keys and values are both normalised paths ("$.OwnerType" -> "$.owner_type", "$.Child.Label" ->
    /// "$.Child.label_text"); the generator emits the dictionary with a case-insensitive comparer.
    /// </summary>
    internal static class FieldPathTranslator
    {
        /// <summary>
        /// Translates one normalised tier-2 field path ("$.A.B" / "$.[\"a b\"]"). Returns the same string
        /// instance when nothing was translated, so callers can use reference equality as the "unchanged" fast path.
        /// </summary>
        internal static string Translate(string normalizedPath, IReadOnlyDictionary<string, string> map)
        {
            if (string.IsNullOrEmpty(normalizedPath)) return normalizedPath;
            if (map == null || map.Count == 0) return normalizedPath;
            if (normalizedPath[0] != '$') return normalizedPath;

            var segments = ParseMemberSegments(normalizedPath, out var prefixEnds);
            if (segments == null || segments.Count == 0) return normalizedPath;

            // Longest matching prefix wins: "$.Child.Label" matches the nested entry before a bare "$.Child" entry.
            for (var len = segments.Count; len >= 1; len--)
            {
                var key = normalizedPath.Substring(0, prefixEnds[len - 1]);
                if (!map.TryGetValue(key, out var mapped) || string.IsNullOrEmpty(mapped)) continue;

                var sb = new StringBuilder(mapped.Length + 16);
                sb.Append(mapped);
                for (var i = len; i < segments.Count; i++) AppendSegment(sb, segments[i]);
                return sb.ToString();
            }

            return normalizedPath;
        }

        internal static void AppendSegment(StringBuilder sb, string name)
        {
            if (IsSimpleWord(name))
            {
                sb.Append('.').Append(name);
            }
            else
            {
                sb.Append(".[");
                AppendJsonQuoted(sb, name);
                sb.Append(']');
            }
        }

        private static bool IsSimpleWord(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (s[0] == '$') return false;
            if (!Tokenizer.IsWordChar(s[0], true)) return false;
            for (var i = 1; i < s.Length; i++)
            {
                if (!Tokenizer.IsWordChar(s[i], false)) return false;
            }
            return true;
        }

        private static void AppendJsonQuoted(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ' || c == '\u2028' || c == '\u2029')
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        /// <summary>
        /// Splits a whole normalised tier-2 path ("$.A.B" / "$.[\"full name\"]") into member names and reports the
        /// end offset (exclusive) of every prefix path, e.g. "$.Child.Label" -> [7, 13] (used as the FieldMap key).
        /// Returns null when the path contains anything other than member steps (index / filter / trailing junk),
        /// because those are not property paths.
        /// </summary>
        private static List<string> ParseMemberSegments(string path, out List<int> prefixEnds)
        {
            prefixEnds = null;
            if (path == null || path.Length < 2 || path[0] != '$') return null;
            var ends = new List<int>();
            var segments = new List<string>();
            var i = 1;
            while (i < path.Length)
            {
                if (path[i] != '.') return null;
                i++;
                if (i >= path.Length) return null;
                if (path[i] == '[')
                {
                    if (!ReadBracketStep(path, ref i, out var name)) return null;
                    segments.Add(name);
                }
                else
                {
                    var wStart = i;
                    if (!Tokenizer.IsWordChar(path[i], true)) return null;
                    i++;
                    while (i < path.Length && path[i] != '.' && Tokenizer.IsWordChar(path[i], false)) i++;
                    if (i < path.Length && path[i] != '.') return null;
                    segments.Add(path.Substring(wStart, i - wStart));
                }
                ends.Add(i);
            }
            prefixEnds = ends;
            return segments;
        }

        /// <summary>Reads a ["json string"] step starting at '['; on failure restores the index and returns false.</summary>
        private static bool ReadBracketStep(string source, ref int i, out string name)
        {
            name = null;
            if (i >= source.Length || source[i] != '[') return false;
            var j = i + 1;
            if (j >= source.Length || (source[j] != '"' && source[j] != '\'')) return false;
            var quote = source[j];
            j++;
            var sb = new StringBuilder();
            while (j < source.Length && source[j] != quote)
            {
                if (source[j] == '\\')
                {
                    j++;
                    if (j >= source.Length) return false;
                    switch (source[j])
                    {
                        case '\\': sb.Append('\\'); break;
                        case '"': sb.Append('"'); break;
                        case '\'': sb.Append('\''); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (j + 4 >= source.Length) return false;
                            if (!ushort.TryParse(source.Substring(j + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)) return false;
                            sb.Append((char)code);
                            j += 4;
                            break;
                        default: sb.Append(source[j]); break;
                    }
                }
                else
                {
                    sb.Append(source[j]);
                }
                j++;
            }
            if (j >= source.Length) return false;
            j++; // closing quote
            if (j >= source.Length || source[j] != ']') return false;
            name = sb.ToString();
            if (name.Length == 0) return false;
            i = j + 1;
            return true;
        }
    }
}
