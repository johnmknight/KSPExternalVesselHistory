/*
 * MiniJSON — embedded JSON parser/serializer for KSPEVH.
 *
 * Based on Calvin Rien's MiniJSON (2013) which itself is based on Patrick van
 * Bergen's parser. Public domain in spirit, MIT-licensed for safety.
 *
 * Why embedded instead of Newtonsoft.Json:
 *   Unity 2019.4's Mono runtime (used by KSP 1.12) cannot resolve
 *   System.Runtime.Serialization v4.0.0.0, which Newtonsoft.Json's JsonWriter
 *   static constructor requires. Both v12 and v13 of Newtonsoft hit this.
 *   MiniJSON has zero external dependencies, so the problem can't recur.
 *
 * API:
 *   Json.Serialize(object) -> string                    compact JSON
 *   Json.Deserialize(string) -> object                  Dictionary<string,object>,
 *                                                       List<object>, string,
 *                                                       long, double, bool, null
 *
 * The deserialized form mirrors the shape KSPEVH already uses (EventEntry.data
 * is a Dictionary<string, object>), so this slots in naturally.
 */

/*
 * Copyright (c) 2013 Calvin Rien
 *
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in
 * all copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
 * THE SOFTWARE.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace KSPEVH.History
{
    /// <summary>
    /// POCO-aware JSON helpers built on top of <see cref="Json"/>. Replaces
    /// the Newtonsoft.Json call sites without changing wire format. Uses
    /// reflection on public fields, which fits every POCO we have today
    /// (EventEntry, VesselSnapshot, KerbalSnapshot, IndexFile, the various
    /// Summary types, HealthPayload).
    /// </summary>
    public static class JsonAdapter
    {
        /// <summary>Serialize any POCO/dict/list/primitive tree to a compact JSON string.</summary>
        public static string Serialize(object value)
        {
            return Json.Serialize(ToSerializable(value));
        }

        /// <summary>Parse a JSON string and project it into a POCO of type T.</summary>
        public static T Deserialize<T>(string json) where T : new()
        {
            var parsed = Json.Deserialize(json) as Dictionary<string, object>;
            return FromDict<T>(parsed);
        }

        /// <summary>
        /// Convert any object tree into the shape MiniJSON understands —
        /// Dictionary&lt;string,object&gt;, List&lt;object&gt;, primitives,
        /// strings, bools, nulls. POCOs are reflected via public fields.
        /// </summary>
        public static object ToSerializable(object value)
        {
            if (value == null) return null;
            if (value is string || value is bool) return value;
            if (value is sbyte || value is byte
                || value is short || value is ushort
                || value is int || value is uint
                || value is long || value is ulong
                || value is float || value is double || value is decimal)
                return value;

            if (value is IDictionary dict)
            {
                var result = new Dictionary<string, object>();
                foreach (DictionaryEntry kv in dict)
                    result[kv.Key?.ToString() ?? "null"] = ToSerializable(kv.Value);
                return result;
            }

            if (value is IEnumerable enumerable)
            {
                var list = new List<object>();
                foreach (var item in enumerable) list.Add(ToSerializable(item));
                return list;
            }

            // POCO: reflect public instance fields.
            var d = new Dictionary<string, object>();
            foreach (var f in value.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                d[f.Name] = ToSerializable(f.GetValue(value));
            return d;
        }

        /// <summary>Project a parsed Dictionary into a typed POCO via reflection.</summary>
        public static T FromDict<T>(Dictionary<string, object> source) where T : new()
        {
            if (source == null) return default;
            var obj = new T();
            foreach (var f in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!source.TryGetValue(f.Name, out var raw)) continue;
                try { f.SetValue(obj, ConvertField(raw, f.FieldType)); }
                catch { /* tolerate one bad field, keep going */ }
            }
            return obj;
        }

        private static object ConvertField(object value, Type targetType)
        {
            if (value == null) return null;

            // Unwrap Nullable<T> — recurse with the underlying type. Nullable
            // value types (e.g. `double?`) box into their underlying when set
            // via reflection, so converting to the underlying is sufficient.
            var nullableUnderlying = Nullable.GetUnderlyingType(targetType);
            if (nullableUnderlying != null) return ConvertField(value, nullableUnderlying);

            if (targetType.IsAssignableFrom(value.GetType())) return value;

            if (targetType == typeof(string)) return value.ToString();
            if (targetType == typeof(bool)) return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
            if (targetType == typeof(int)) return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            if (targetType == typeof(uint)) return Convert.ToUInt32(value, CultureInfo.InvariantCulture);
            if (targetType == typeof(long)) return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            if (targetType == typeof(double)) return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (targetType == typeof(float)) return Convert.ToSingle(value, CultureInfo.InvariantCulture);

            if (targetType == typeof(List<string>))
            {
                var list = value as List<object>;
                var res = new List<string>();
                if (list != null)
                    foreach (var item in list) res.Add(item?.ToString());
                return res;
            }

            if (targetType == typeof(Dictionary<string, object>))
            {
                return value as Dictionary<string, object> ?? new Dictionary<string, object>();
            }

            return value;
        }
    }

    /// <summary>Minimal JSON parser/serializer; see file header for rationale.</summary>
    public static class Json
    {
        /// <summary>Parse a JSON string. Returns null on empty/invalid input.</summary>
        public static object Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            return Parser.Parse(json);
        }

        /// <summary>Serialize an object tree (Dictionary/List/primitive) to compact JSON.</summary>
        public static string Serialize(object obj)
        {
            return Serializer.Serialize(obj);
        }

        // -------- Parser --------
        private sealed class Parser : IDisposable
        {
            private const string WORD_BREAK = "{}[],:\"";

            private static bool IsWordBreak(char c) =>
                char.IsWhiteSpace(c) || WORD_BREAK.IndexOf(c) != -1;

            private enum TOKEN
            {
                NONE, CURLY_OPEN, CURLY_CLOSE, SQUARED_OPEN, SQUARED_CLOSE,
                COLON, COMMA, STRING, NUMBER, TRUE, FALSE, NULL
            }

            private StringReader _r;

            private Parser(string s) { _r = new StringReader(s); }
            public void Dispose() { _r.Dispose(); _r = null; }

            public static object Parse(string s)
            {
                using (var p = new Parser(s)) return p.ParseValue();
            }

            private Dictionary<string, object> ParseObject()
            {
                var table = new Dictionary<string, object>();
                _r.Read(); // consume '{'
                while (true)
                {
                    switch (NextToken)
                    {
                        case TOKEN.NONE: return null;
                        case TOKEN.COMMA: continue;
                        case TOKEN.CURLY_CLOSE: return table;
                        default:
                            string name = ParseString();
                            if (name == null) return null;
                            if (NextToken != TOKEN.COLON) return null;
                            _r.Read(); // consume ':'
                            table[name] = ParseValue();
                            break;
                    }
                }
            }

            private List<object> ParseArray()
            {
                var array = new List<object>();
                _r.Read(); // consume '['
                bool parsing = true;
                while (parsing)
                {
                    TOKEN t = NextToken;
                    switch (t)
                    {
                        case TOKEN.NONE: return null;
                        case TOKEN.COMMA: continue;
                        case TOKEN.SQUARED_CLOSE: parsing = false; break;
                        default: array.Add(ParseByToken(t)); break;
                    }
                }
                return array;
            }

            private object ParseValue() => ParseByToken(NextToken);

            private object ParseByToken(TOKEN t)
            {
                switch (t)
                {
                    case TOKEN.STRING: return ParseString();
                    case TOKEN.NUMBER: return ParseNumber();
                    case TOKEN.CURLY_OPEN: return ParseObject();
                    case TOKEN.SQUARED_OPEN: return ParseArray();
                    case TOKEN.TRUE: return true;
                    case TOKEN.FALSE: return false;
                    case TOKEN.NULL: return null;
                    default: return null;
                }
            }

            private string ParseString()
            {
                var sb = new StringBuilder();
                _r.Read(); // consume opening '"'
                bool parsing = true;
                while (parsing)
                {
                    if (_r.Peek() == -1) break;
                    char c = NextChar;
                    switch (c)
                    {
                        case '"': parsing = false; break;
                        case '\\':
                            if (_r.Peek() == -1) { parsing = false; break; }
                            c = NextChar;
                            switch (c)
                            {
                                case '"': case '\\': case '/': sb.Append(c); break;
                                case 'b': sb.Append('\b'); break;
                                case 'f': sb.Append('\f'); break;
                                case 'n': sb.Append('\n'); break;
                                case 'r': sb.Append('\r'); break;
                                case 't': sb.Append('\t'); break;
                                case 'u':
                                    var hex = new char[4];
                                    for (int i = 0; i < 4; i++) hex[i] = NextChar;
                                    sb.Append((char)Convert.ToInt32(new string(hex), 16));
                                    break;
                            }
                            break;
                        default: sb.Append(c); break;
                    }
                }
                return sb.ToString();
            }

            private object ParseNumber()
            {
                string n = NextWord;
                if (n.IndexOf('.') == -1 && n.IndexOf('e') == -1 && n.IndexOf('E') == -1)
                {
                    long.TryParse(n, NumberStyles.Any, CultureInfo.InvariantCulture, out long pi);
                    return pi;
                }
                double.TryParse(n, NumberStyles.Any, CultureInfo.InvariantCulture, out double pd);
                return pd;
            }

            private void EatWhitespace()
            {
                while (_r.Peek() != -1 && char.IsWhiteSpace((char)_r.Peek())) _r.Read();
            }

            private char PeekChar => Convert.ToChar(_r.Peek());
            private char NextChar => Convert.ToChar(_r.Read());

            private string NextWord
            {
                get
                {
                    var sb = new StringBuilder();
                    while (_r.Peek() != -1 && !IsWordBreak(PeekChar)) sb.Append(NextChar);
                    return sb.ToString();
                }
            }

            private TOKEN NextToken
            {
                get
                {
                    EatWhitespace();
                    if (_r.Peek() == -1) return TOKEN.NONE;
                    switch (PeekChar)
                    {
                        case '{': return TOKEN.CURLY_OPEN;
                        case '}': _r.Read(); return TOKEN.CURLY_CLOSE;
                        case '[': return TOKEN.SQUARED_OPEN;
                        case ']': _r.Read(); return TOKEN.SQUARED_CLOSE;
                        case ',': _r.Read(); return TOKEN.COMMA;
                        case '"': return TOKEN.STRING;
                        case ':': return TOKEN.COLON;
                        case '0': case '1': case '2': case '3': case '4':
                        case '5': case '6': case '7': case '8': case '9':
                        case '-':
                            return TOKEN.NUMBER;
                    }
                    string w = NextWord;
                    switch (w)
                    {
                        case "false": return TOKEN.FALSE;
                        case "true": return TOKEN.TRUE;
                        case "null": return TOKEN.NULL;
                    }
                    return TOKEN.NONE;
                }
            }
        }

        // -------- Serializer --------
        private sealed class Serializer
        {
            private readonly StringBuilder _sb = new StringBuilder();

            public static string Serialize(object value)
            {
                var s = new Serializer();
                s.SerializeValue(value);
                return s._sb.ToString();
            }

            private void SerializeValue(object value)
            {
                if (value == null) { _sb.Append("null"); return; }
                if (value is string s) { SerializeString(s); return; }
                if (value is bool b) { _sb.Append(b ? "true" : "false"); return; }
                if (value is char c) { SerializeString(new string(c, 1)); return; }
                if (value is IDictionary dict) { SerializeObject(dict); return; }
                if (value is IList list) { SerializeArray(list); return; }
                if (value is IEnumerable ie) { SerializeEnumerable(ie); return; }
                SerializeOther(value);
            }

            private void SerializeObject(IDictionary obj)
            {
                _sb.Append('{');
                bool first = true;
                foreach (DictionaryEntry kv in obj)
                {
                    if (!first) _sb.Append(',');
                    SerializeString(kv.Key?.ToString() ?? "null");
                    _sb.Append(':');
                    SerializeValue(kv.Value);
                    first = false;
                }
                _sb.Append('}');
            }

            private void SerializeArray(IList arr)
            {
                _sb.Append('[');
                for (int i = 0; i < arr.Count; i++)
                {
                    if (i > 0) _sb.Append(',');
                    SerializeValue(arr[i]);
                }
                _sb.Append(']');
            }

            private void SerializeEnumerable(IEnumerable e)
            {
                _sb.Append('[');
                bool first = true;
                foreach (var item in e)
                {
                    if (!first) _sb.Append(',');
                    SerializeValue(item);
                    first = false;
                }
                _sb.Append(']');
            }

            private void SerializeString(string str)
            {
                _sb.Append('"');
                foreach (char c in str)
                {
                    switch (c)
                    {
                        case '"': _sb.Append("\\\""); break;
                        case '\\': _sb.Append("\\\\"); break;
                        case '\b': _sb.Append("\\b"); break;
                        case '\f': _sb.Append("\\f"); break;
                        case '\n': _sb.Append("\\n"); break;
                        case '\r': _sb.Append("\\r"); break;
                        case '\t': _sb.Append("\\t"); break;
                        default:
                            int cp = Convert.ToInt32(c);
                            if (cp >= 32 && cp <= 126) _sb.Append(c);
                            else _sb.Append("\\u").Append(cp.ToString("x4", CultureInfo.InvariantCulture));
                            break;
                    }
                }
                _sb.Append('"');
            }

            private void SerializeOther(object value)
            {
                if (value is float f)
                    _sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                else if (value is double d)
                    _sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                else if (value is decimal dec)
                    _sb.Append(dec.ToString(CultureInfo.InvariantCulture));
                else if (value is sbyte || value is byte
                      || value is short || value is ushort
                      || value is int || value is uint
                      || value is long || value is ulong)
                    _sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                else
                    SerializeString(value.ToString());
            }
        }
    }
}
