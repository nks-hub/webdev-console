using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NKS.WebDevConsole.Daemon.Mcp;

/// <summary>
/// Removes secrets from the tool-argument summary of an MCP audit row before
/// it is stored (and shown in the GUI). The MCP server redacts them too
/// (services/mcp-server/src/auditLog.ts, same key rule); this is the daemon's
/// own copy of that rule for any other caller of POST /api/mcp/tool-calls.
/// </summary>
public static partial class McpAuditRedactor
{
    public const string Placeholder = "[redacted]";

    // Keep non-ASCII text readable in the rewritten summary (it is shown as text, not HTML).
    private static readonly JsonSerializerOptions Compact =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Keys whose values are secrets: any name containing pass, pwd, secret,
    /// token, credential or salt, and names of keys such as APP_KEY or apiKey.
    /// </summary>
    public static bool IsSecretKey(string key) => SecretKey().IsMatch(key);

    [GeneratedRegex("pass|pwd|secret|token|credential|salt|(api|app|access|private|encryption|signing|auth)[_-]?key",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretKey();

    // The quoted value after IDENTIFIED BY / IDENTIFIED WITH x AS / PASSWORD = / PASSWORD(
    // in SQL; the closing quote may be missing in text that was cut short. Inside
    // JSON text a double quote is written \"; a bare one right after the word ends a JSON key.
    [GeneratedRegex("""(?<head>\b(?:identified\s+(?:with\s+\S+\s+)?(?:by|as)(?:\s+password)?|password(?:\s+for\s+\S+(?=\s*=))?\s*=?\s*(?:password\s*)?)\s*\(?\s*)(?<q>'|\\"|(?<=[\s=(])")(?:(?!\k<q>)[\s\S]|\k<q>\k<q>)*(?:\k<q>)?""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SqlPassword();

    // scheme://user:password@host, as in DATABASE_URL.
    [GeneratedRegex("""(?<head>\b[a-z][a-z0-9+.\-]*://[^\s:/@'"]*:)[^\s@'"]+(?=@)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPassword();

    // MySQL quotes the statement from the point it could not parse.
    [GeneratedRegex("""\bnear '[\s\S]*' at line \d+""", RegexOptions.CultureInvariant)]
    private static partial Regex SqlNear();

    private static string RedactValue(string value) =>
        UrlPassword().Replace(SqlPassword().Replace(value, "${head}${q}" + Placeholder + "${q}"), "${head}" + Placeholder);

    /// <summary>
    /// The error message of a call. When its arguments held a secret, the
    /// statement excerpt MySQL quotes in a syntax error goes too, since it may
    /// start in the middle of the secret.
    /// </summary>
    public static string? RedactError(string? message, string? redactedSummary)
    {
        if (string.IsNullOrEmpty(message)) return message;
        var text = RedactText(message);
        return redactedSummary?.Contains(Placeholder, StringComparison.Ordinal) == true
            ? SqlNear().Replace(text, "near " + Placeholder)
            : text;
    }

    // "key": value — value is a string (possibly cut off by truncation) or a
    // bare scalar. Objects and arrays under a secret key are cut at their
    // opening bracket (the rest of the summary may be truncated JSON anyway).
    [GeneratedRegex("""(?<key>"(?:[^"\\]|\\.)*")(?<sep>\s*:\s*)(?<value>"(?:[^"\\]|\\.)*"?|[^,}\]\s]+|[\[{])""")]
    private static partial Regex KeyValue();

    /// <summary>
    /// Returns <paramref name="summary"/> with every secret value replaced by
    /// <see cref="Placeholder"/>. Whole JSON is parsed and rewritten; a summary
    /// the MCP server cut short (not valid JSON) is redacted textually.
    /// </summary>
    public static string? Redact(string? summary)
    {
        if (string.IsNullOrEmpty(summary)) return summary;
        try
        {
            var node = JsonNode.Parse(summary);
            if (node is JsonObject or JsonArray)
                return RedactNode(node) ? node.ToJsonString(Compact) : summary;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Truncated, not JSON, or duplicate keys: fall through to the textual pass.
        }
        return RedactText(summary);
    }

    private static bool RedactNode(JsonNode? node)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    if (IsSecretKey(name))
                    {
                        obj[name] = Placeholder;
                        changed = true;
                    }
                    else
                    {
                        changed |= RedactNode(obj[name]);
                    }
                }
                break;
            case JsonArray arr:
                foreach (var item in arr.ToList())
                    changed |= RedactNode(item);
                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                var clean = RedactValue(text);
                if (clean == text) break;
                value.ReplaceWith(clean);
                changed = true;
                break;
        }
        return changed;
    }

    private static string RedactText(string text)
    {
        text = RedactValue(text);
        var sb = new System.Text.StringBuilder(text.Length);
        var pos = 0;
        foreach (Match m in KeyValue().Matches(text))
        {
            string key;
            try { key = JsonSerializer.Deserialize<string>(m.Groups["key"].Value) ?? ""; }
            catch (JsonException) { key = m.Groups["key"].Value; }
            if (!IsSecretKey(key)) continue;

            sb.Append(text, pos, m.Index - pos)
              .Append(m.Groups["key"].Value).Append(m.Groups["sep"].Value)
              .Append('"').Append(Placeholder).Append('"');
            pos = m.Index + m.Length;
            // An object or array under a secret key: drop the rest, its end
            // cannot be found reliably in text that may be cut short.
            if (m.Groups["value"].Value is "[" or "{")
                return sb.Append("...").ToString();
        }
        return sb.Append(text, pos, text.Length - pos).ToString();
    }
}
