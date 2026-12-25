using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AuditFlow.Internal
{
    /// <summary>
    /// Minimal dependency-free JSON primitives used by AuditFlow (netstandard2.0, no System.Text.Json).
    /// </summary>
    internal static class AuditJson
    {
        private const string HexDigits = "0123456789ABCDEF";

        /// <summary>
        /// Writes a JSON string literal (or <c>null</c>) with RFC 8259 escaping. Control characters,
        /// U+007F, U+2028/U+2029 and unpaired surrogates are emitted as <c>\uXXXX</c>.
        /// </summary>
        public static void WriteString(StringBuilder sb, string? value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (ch < 0x20 || ch == 0x7F || ch == '\u2028' || ch == '\u2029')
                        {
                            AppendUnicodeEscape(sb, ch);
                        }
                        else if (char.IsHighSurrogate(ch))
                        {
                            if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                            {
                                sb.Append(ch).Append(value[i + 1]);
                                i++;
                            }
                            else
                            {
                                AppendUnicodeEscape(sb, ch);
                            }
                        }
                        else if (char.IsLowSurrogate(ch))
                        {
                            AppendUnicodeEscape(sb, ch);
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        private static void AppendUnicodeEscape(StringBuilder sb, char ch)
        {
            sb.Append("\\u")
              .Append(HexDigits[(ch >> 12) & 0xF])
              .Append(HexDigits[(ch >> 8) & 0xF])
              .Append(HexDigits[(ch >> 4) & 0xF])
              .Append(HexDigits[ch & 0xF]);
        }

        /// <summary>
        /// Escapes a property name as an RFC 6901 JSON Pointer reference token (<c>~</c> to <c>~0</c>, <c>/</c> to <c>~1</c>).
        /// </summary>
        public static string EscapePointerToken(string token)
        {
            if (token.IndexOf('~') < 0 && token.IndexOf('/') < 0)
                return token;
            return token.Replace("~", "~0").Replace("/", "~1");
        }
    }

    /// <summary>
    /// Forward-only recursive-descent JSON reader sufficient for parsing audit payloads.
    /// </summary>
    internal sealed class AuditJsonReader
    {
        private const int MaxDepth = 64;
        private readonly string _json;
        private int _pos;

        public AuditJsonReader(string json)
        {
            _json = json;
        }

        public bool AtEnd
        {
            get
            {
                SkipWhitespace();
                return _pos >= _json.Length;
            }
        }

        public char Peek()
        {
            SkipWhitespace();
            if (_pos >= _json.Length) throw Error("Unexpected end of input");
            return _json[_pos];
        }

        public void Expect(char ch)
        {
            if (Peek() != ch) throw Error("Expected '" + ch + "'");
            _pos++;
        }

        public bool TryConsume(char ch)
        {
            if (Peek() != ch) return false;
            _pos++;
            return true;
        }

        /// <summary>Reads a string, number, boolean or null scalar and returns its textual form.</summary>
        public string? ReadScalarAsString()
        {
            char ch = Peek();
            if (ch == '"') return ReadString();
            if (ch == 'n') { ExpectLiteral("null"); return null; }
            if (ch == 't') { ExpectLiteral("true"); return "true"; }
            if (ch == 'f') { ExpectLiteral("false"); return "false"; }
            if (ch == '-' || (ch >= '0' && ch <= '9')) return ReadNumber();
            throw Error("Expected a scalar value");
        }

        /// <summary>Reads a boolean value; JSON <c>null</c> is treated as <c>false</c>.</summary>
        public bool ReadBoolean()
        {
            char ch = Peek();
            if (ch == 't') { ExpectLiteral("true"); return true; }
            if (ch == 'f') { ExpectLiteral("false"); return false; }
            if (ch == 'n') { ExpectLiteral("null"); return false; }
            throw Error("Expected a boolean value");
        }

        public string ReadString()
        {
            Expect('"');
            var sb = new StringBuilder();
            while (true)
            {
                if (_pos >= _json.Length) throw Error("Unterminated string");
                char ch = _json[_pos++];
                if (ch == '"') return sb.ToString();
                if (ch < 0x20) throw Error("Unescaped control character in string");
                if (ch != '\\')
                {
                    sb.Append(ch);
                    continue;
                }

                if (_pos >= _json.Length) throw Error("Unterminated escape sequence");
                char esc = _json[_pos++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (_pos + 4 > _json.Length) throw Error("Truncated unicode escape");
                        if (!int.TryParse(_json.Substring(_pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                            throw Error("Invalid unicode escape");
                        sb.Append((char)code);
                        _pos += 4;
                        break;
                    default:
                        throw Error("Invalid escape sequence");
                }
            }
        }

        /// <summary>Skips any JSON value, including nested objects and arrays.</summary>
        public void SkipValue(int depth = 0)
        {
            if (depth > MaxDepth) throw Error("Maximum nesting depth exceeded");
            char ch = Peek();
            if (ch == '{')
            {
                _pos++;
                if (TryConsume('}')) return;
                do
                {
                    ReadString();
                    Expect(':');
                    SkipValue(depth + 1);
                } while (TryConsume(','));
                Expect('}');
            }
            else if (ch == '[')
            {
                _pos++;
                if (TryConsume(']')) return;
                do
                {
                    SkipValue(depth + 1);
                } while (TryConsume(','));
                Expect(']');
            }
            else
            {
                ReadScalarAsString();
            }
        }

        private string ReadNumber()
        {
            int start = _pos;
            if (_json[_pos] == '-') _pos++;
            while (_pos < _json.Length)
            {
                char c = _json[_pos];
                if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-')
                    _pos++;
                else
                    break;
            }
            var text = _json.Substring(start, _pos - start);
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                throw Error("Invalid number");
            return text;
        }

        private void ExpectLiteral(string literal)
        {
            if (string.CompareOrdinal(_json, _pos, literal, 0, literal.Length) != 0)
                throw Error("Expected '" + literal + "'");
            _pos += literal.Length;
        }

        private void SkipWhitespace()
        {
            while (_pos < _json.Length)
            {
                char c = _json[_pos];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') _pos++;
                else break;
            }
        }

        private FormatException Error(string message)
        {
            return new FormatException(message + " at position " + _pos.ToString(CultureInfo.InvariantCulture) + ".");
        }
    }
}
