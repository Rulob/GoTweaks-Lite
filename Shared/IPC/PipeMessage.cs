using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Shared.Enums;
using Windows.Foundation.Collections;

namespace Shared.IPC
{
    /// <summary>
    /// Message format for Named Pipe communication between widget and helper.
    /// Provides JSON serialization/deserialization compatible with ValueSet format.
    /// </summary>
    public class PipeMessage
    {
        /// <summary>
        /// Unique request ID for correlating requests with responses.
        /// Set by client, echoed by server. 0 means async push (no correlation needed).
        /// </summary>
        public int RequestId { get; set; }

        /// <summary>
        /// Command type (Get, Set, Response)
        /// </summary>
        public Command Command { get; set; }

        /// <summary>
        /// Function/property being accessed
        /// </summary>
        public Function Function { get; set; }

        /// <summary>
        /// Content/value (string representation)
        /// </summary>
        public string Content { get; set; }

        /// <summary>
        /// Additional key-value pairs
        /// </summary>
        public Dictionary<string, object> Extra { get; set; } = new Dictionary<string, object>();

        /// <summary>
        /// Creates a PipeMessage from a ValueSet
        /// </summary>
        public static PipeMessage FromValueSet(ValueSet valueSet)
        {
            var msg = new PipeMessage();

            if (valueSet.TryGetValue(nameof(RequestId), out var reqObj) && reqObj != null)
            {
                msg.RequestId = Convert.ToInt32(reqObj, CultureInfo.InvariantCulture);
            }

            if (valueSet.TryGetValue(nameof(Command), out var cmdObj))
            {
                msg.Command = (Command)Convert.ToInt32(cmdObj, CultureInfo.InvariantCulture);
            }

            if (valueSet.TryGetValue(nameof(Function), out var funcObj))
            {
                msg.Function = (Function)Convert.ToInt32(funcObj, CultureInfo.InvariantCulture);
            }

            if (valueSet.TryGetValue(nameof(Content), out var contentObj))
            {
                if (contentObj is IFormattable formattable && (contentObj is double || contentObj is float || contentObj is decimal))
                    msg.Content = formattable.ToString(null, CultureInfo.InvariantCulture);
                else
                    msg.Content = contentObj?.ToString();
            }

            // Copy other properties
            foreach (var kvp in valueSet)
            {
                if (kvp.Key != nameof(RequestId) && kvp.Key != nameof(Command) && kvp.Key != nameof(Function) && kvp.Key != nameof(Content))
                {
                    msg.Extra[kvp.Key] = kvp.Value;
                }
            }

            return msg;
        }

        /// <summary>
        /// Converts to a ValueSet for compatibility with existing code
        /// </summary>
        public ValueSet ToValueSet()
        {
            var valueSet = new ValueSet
            {
                { nameof(Command), (int)Command },
                { nameof(Function), (int)Function }
            };

            if (Content != null)
            {
                valueSet[nameof(Content)] = Content;
            }

            foreach (var kvp in Extra)
            {
                if (kvp.Key != nameof(RequestId) && kvp.Key != nameof(Command) && kvp.Key != nameof(Function) && kvp.Key != nameof(Content))
                {
                    valueSet[kvp.Key] = kvp.Value;
                }
            }

            return valueSet;
        }

        /// <summary>
        /// Serializes to JSON string
        /// </summary>
        public string ToJson()
        {
            var sb = new StringBuilder();
            sb.Append("{");
            sb.Append($"\"RequestId\":{RequestId.ToString(CultureInfo.InvariantCulture)}");
            sb.Append($",\"Command\":{((int)Command).ToString(CultureInfo.InvariantCulture)}");
            sb.Append($",\"Function\":{((int)Function).ToString(CultureInfo.InvariantCulture)}");

            if (Content != null)
            {
                sb.Append($",\"Content\":\"{EscapeJson(Content)}\"");
            }

            foreach (var kvp in Extra)
            {
                if (kvp.Key == nameof(RequestId) || kvp.Key == nameof(Command) || kvp.Key == nameof(Function) || kvp.Key == nameof(Content))
                    continue;
                sb.Append($",\"{EscapeJson(kvp.Key)}\":");
                sb.Append(ValueToJson(kvp.Value));
            }

            sb.Append("}");
            return sb.ToString();
        }

        /// <summary>
        /// Deserializes from a top-level JSON object string using a single-pass scanner
        /// so nested escaped JSON strings (e.g. BatchData) can never interfere with top-level fields.
        /// </summary>
        public static PipeMessage FromJson(string json)
        {
            var msg = new PipeMessage();
            if (string.IsNullOrWhiteSpace(json))
                return msg;

            try
            {
                int i = 0;
                int len = json.Length;
                SkipWhitespace(json, ref i);
                if (i >= len || json[i] != '{')
                    return msg;
                i++; // consume '{'

                while (i < len)
                {
                    SkipWhitespace(json, ref i);
                    if (i >= len || json[i] == '}')
                        break;

                    if (json[i] == ',')
                    {
                        i++;
                        continue;
                    }

                    if (!TryReadJsonString(json, ref i, out string key))
                        break;

                    SkipWhitespace(json, ref i);
                    if (i >= len || json[i] != ':')
                        break;
                    i++; // consume ':'

                    SkipWhitespace(json, ref i);
                    if (i >= len)
                        break;

                    bool isString = false;
                    string rawValue = null;
                    char c = json[i];

                    if (c == '"')
                    {
                        isString = true;
                        if (!TryReadJsonString(json, ref i, out rawValue))
                            break;
                    }
                    else if (c == '{' || c == '[')
                    {
                        if (!TryReadComposite(json, ref i, out rawValue))
                            break;
                    }
                    else
                    {
                        int start = i;
                        while (i < len && json[i] != ',' && json[i] != '}' && !char.IsWhiteSpace(json[i]))
                        {
                            i++;
                        }
                        rawValue = json.Substring(start, i - start);
                    }

                    AssignField(msg, key, rawValue, isString);
                }
            }
            catch
            {
                // Return partial/empty message on parse error
            }

            return msg;
        }

        private static void AssignField(PipeMessage msg, string key, string rawValue, bool isString)
        {
            if (key == nameof(RequestId))
            {
                if (!isString && int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int reqId))
                    msg.RequestId = reqId;
                return;
            }

            if (key == nameof(Command))
            {
                if (!isString && int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cmd))
                    msg.Command = (Command)cmd;
                return;
            }

            if (key == nameof(Function))
            {
                if (!isString && int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int func))
                    msg.Function = (Function)func;
                return;
            }

            if (key == nameof(Content))
            {
                if (isString)
                {
                    msg.Content = rawValue;
                }
                else if (string.Equals(rawValue, "true", StringComparison.OrdinalIgnoreCase))
                {
                    // Store as "True"/"False" for .NET bool.Parse compatibility
                    msg.Content = "True";
                }
                else if (string.Equals(rawValue, "false", StringComparison.OrdinalIgnoreCase))
                {
                    msg.Content = "False";
                }
                else if (string.Equals(rawValue, "null", StringComparison.Ordinal))
                {
                    msg.Content = null;
                }
                else
                {
                    msg.Content = rawValue;
                }
                return;
            }

            if (isString)
            {
                msg.Extra[key] = rawValue;
            }
            else if (rawValue == "true")
            {
                msg.Extra[key] = true;
            }
            else if (rawValue == "false")
            {
                msg.Extra[key] = false;
            }
            else if (rawValue == "null")
            {
                msg.Extra[key] = null;
            }
            else if (rawValue.IndexOf('.') >= 0 || rawValue.IndexOf('e') >= 0 || rawValue.IndexOf('E') >= 0)
            {
                if (double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    msg.Extra[key] = d;
            }
            else if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
            {
                msg.Extra[key] = l;
            }
            else
            {
                msg.Extra[key] = rawValue;
            }
        }

        private static void SkipWhitespace(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                i++;
        }

        private static bool TryReadJsonString(string s, ref int i, out string value)
        {
            value = null;
            if (i >= s.Length || s[i] != '"')
                return false;
            i++; // consume opening '"'
            int start = i;
            bool hasEscape = false;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\\')
                {
                    hasEscape = true;
                    i += 2;
                    continue;
                }
                if (c == '"')
                {
                    string raw = s.Substring(start, i - start);
                    i++; // consume closing '"'
                    value = hasEscape ? UnescapeJson(raw) : raw;
                    return true;
                }
                i++;
            }
            return false;
        }

        private static bool TryReadComposite(string s, ref int i, out string raw)
        {
            raw = null;
            int start = i;
            int depth = 0;
            bool inString = false;
            while (i < s.Length)
            {
                char c = s[i];
                if (inString)
                {
                    if (c == '\\') { i += 2; continue; }
                    if (c == '"') inString = false;
                }
                else
                {
                    if (c == '"') inString = true;
                    else if (c == '{' || c == '[') depth++;
                    else if (c == '}' || c == ']')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            i++;
                            raw = s.Substring(start, i - start);
                            return true;
                        }
                    }
                }
                i++;
            }
            return false;
        }

        private static string EscapeJson(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20)
                            sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string UnescapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";

            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char next = s[i + 1];
                    switch (next)
                    {
                        case '"': sb.Append('"'); i++; break;
                        case '\\': sb.Append('\\'); i++; break;
                        case '/': sb.Append('/'); i++; break;
                        case 'n': sb.Append('\n'); i++; break;
                        case 'r': sb.Append('\r'); i++; break;
                        case 't': sb.Append('\t'); i++; break;
                        case 'b': sb.Append('\b'); i++; break;
                        case 'f': sb.Append('\f'); i++; break;
                        case 'u':
                            if (i + 5 < s.Length && int.TryParse(s.Substring(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                            {
                                sb.Append((char)code);
                                i += 5;
                            }
                            else
                            {
                                sb.Append(c);
                            }
                            break;
                        default: sb.Append(c); break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static string ValueToJson(object value)
        {
            if (value == null) return "null";
            if (value is string s) return $"\"{EscapeJson(s)}\"";
            if (value is bool b) return b ? "true" : "false";
            if (value is int i) return i.ToString(CultureInfo.InvariantCulture);
            if (value is long l) return l.ToString(CultureInfo.InvariantCulture);
            if (value is double d) return double.IsNaN(d) || double.IsInfinity(d) ? "0" : d.ToString("R", CultureInfo.InvariantCulture);
            if (value is float f) return float.IsNaN(f) || float.IsInfinity(f) ? "0" : f.ToString("R", CultureInfo.InvariantCulture);
            if (value is decimal m) return m.ToString(CultureInfo.InvariantCulture);
            if (value is uint ui) return ui.ToString(CultureInfo.InvariantCulture);
            if (value is ulong ul) return ul.ToString(CultureInfo.InvariantCulture);
            return $"\"{EscapeJson(value.ToString())}\"";
        }

        public override string ToString()
        {
            return $"PipeMessage[{Command} {Function}: {Content?.Substring(0, Math.Min(50, Content?.Length ?? 0))}...]";
        }
    }
}
