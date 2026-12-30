using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Tez.Protocol
{
    /// <summary>
    /// The few JSON operations the SDK needs that JsonUtility cannot do:
    /// writing dictionaries and lists, and reading one top-level member of
    /// arbitrary shape out of a frame.
    /// </summary>
    internal static class TezJson
    {
        const int MaxDepth = 32;

        // ── writing ───────────────────────────────────────────────────────

        /// <summary>
        /// Serialize null, strings, booleans, numbers, enums (as numbers),
        /// dictionaries, sequences and, through JsonUtility, any other
        /// serializable type (Vector3, [Serializable] classes).
        /// </summary>
        public static string Serialize(object value)
        {
            var sb = new StringBuilder(128);
            Write(sb, value, 0);
            return sb.ToString();
        }

        static void Write(StringBuilder sb, object value, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new ArgumentException($"JSON data is nested deeper than {MaxDepth} levels (or refers to itself).");
            }

            switch (value)
            {
                case null:
                    sb.Append("null");
                    return;
                case string s:
                    WriteString(sb, s);
                    return;
                case char c:
                    WriteString(sb, c.ToString());
                    return;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    return;
                case float f:
                    sb.Append(float.IsNaN(f) || float.IsInfinity(f) ? "null" : f.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case double d:
                    sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case Enum e:
                    sb.Append(e.ToString("D"));
                    return;
                case sbyte _:
                case byte _:
                case short _:
                case ushort _:
                case int _:
                case uint _:
                case long _:
                case ulong _:
                case decimal _:
                    sb.Append(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture));
                    return;
                case IDictionary dictionary:
                    WriteObject(sb, dictionary, depth);
                    return;
                case IEnumerable<KeyValuePair<string, object>> pairs:
                    WriteObject(sb, pairs, depth);
                    return;
                case IEnumerable sequence:
                {
                    sb.Append('[');
                    bool first = true;
                    foreach (var item in sequence)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Write(sb, item, depth + 1);
                    }
                    sb.Append(']');
                    return;
                }
                default:
                    sb.Append(JsonUtility.ToJson(value));
                    return;
            }
        }

        static void WriteObject(StringBuilder sb, IDictionary dictionary, int depth)
        {
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry entry in dictionary)
            {
                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, Convert.ToString(entry.Key, CultureInfo.InvariantCulture));
                sb.Append(':');
                Write(sb, entry.Value, depth + 1);
            }
            sb.Append('}');
        }

        static void WriteObject(StringBuilder sb, IEnumerable<KeyValuePair<string, object>> pairs, int depth)
        {
            sb.Append('{');
            bool first = true;
            foreach (var pair in pairs)
            {
                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, pair.Key);
                sb.Append(':');
                Write(sb, pair.Value, depth + 1);
            }
            sb.Append('}');
        }

        static void WriteString(StringBuilder sb, string value)
        {
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // ── reading ───────────────────────────────────────────────────────

        /// <summary>
        /// The value of a member of the outermost object: strings unescaped,
        /// everything else as raw JSON. Null when absent, null or malformed.
        /// Members of nested objects are never matched.
        /// </summary>
        public static string GetField(string json, string name)
        {
            if (string.IsNullOrEmpty(json))
            {
                return null;
            }
            int i = SkipSpace(json, 0);
            if (i >= json.Length || json[i] != '{')
            {
                return null;
            }
            i++;
            while (true)
            {
                i = SkipSpace(json, i);
                if (i >= json.Length || json[i] != '"')
                {
                    return null; // end of object
                }
                int keyStart = i;
                i = SkipValue(json, i);
                string key = Unescape(json, keyStart, i);
                i = SkipSpace(json, i);
                if (i >= json.Length || json[i] != ':')
                {
                    return null;
                }
                int start = SkipSpace(json, i + 1);
                if (start >= json.Length)
                {
                    return null;
                }
                i = SkipValue(json, start);
                if (key == name)
                {
                    if (json[start] == '"')
                    {
                        return Unescape(json, start, i);
                    }
                    string raw = json.Substring(start, i - start);
                    return raw == "null" ? null : raw;
                }
                i = SkipSpace(json, i);
                if (i >= json.Length || json[i] != ',')
                {
                    return null;
                }
                i++;
            }
        }

        static int SkipSpace(string json, int i)
        {
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            return i;
        }

        /// <summary>Index just past the value starting at i.</summary>
        static int SkipValue(string json, int i)
        {
            char c = json[i];
            if (c != '"' && c != '{' && c != '[')
            {
                while (i < json.Length && json[i] != ',' && json[i] != '}' && json[i] != ']' && !char.IsWhiteSpace(json[i])) i++;
                return i;
            }

            int depth = 0;
            bool inString = false;
            for (; i < json.Length; i++)
            {
                c = json[i];
                if (inString)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inString = false;
                }
                else if (c == '"') inString = true;
                else if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']') depth--;

                if (!inString && depth == 0) return i + 1;
            }
            return json.Length;
        }

        /// <summary>Decode the string literal in [start, end), quotes included.</summary>
        static string Unescape(string json, int start, int end)
        {
            var sb = new StringBuilder(end - start);
            for (int i = start + 1; i < end - 1; i++)
            {
                char c = json[i];
                if (c != '\\' || i + 1 >= end - 1)
                {
                    sb.Append(c);
                    continue;
                }
                c = json[++i];
                switch (c)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u' when i + 4 < end && ushort.TryParse(json.Substring(i + 1, 4),
                        NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code):
                        sb.Append((char)code);
                        i += 4;
                        break;
                    default: sb.Append(c); break; // \" \\ \/
                }
            }
            return sb.ToString();
        }
    }
}
