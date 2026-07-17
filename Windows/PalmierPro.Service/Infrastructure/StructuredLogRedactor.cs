using System.Text.RegularExpressions;

namespace PalmierPro.Windows.Infrastructure;

public static class StructuredLogRedactor
{
    private static readonly Regex HexToken = new("(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Authorization = new("(?i)(bearer|basic)\\s+[^\\s,;]+", RegexOptions.Compiled);

    public static object? Redact(string key, object? value)
    {
        if (IsSensitiveKey(key)) return "[REDACTED]";
        return value switch
        {
            null => null,
            string text => RedactText(text),
            bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => value,
            DateTime or DateTimeOffset or Guid => value,
            _ => RedactText(value.ToString() ?? "")
        };
    }

    public static string RedactText(string value)
    {
        var text = HexToken.Replace(value, "[REDACTED_TOKEN]");
        return Authorization.Replace(text, "$1 [REDACTED]");
    }

    private static bool IsSensitiveKey(string key) =>
        !key.Equals("tokenLength", StringComparison.OrdinalIgnoreCase) &&
        !key.Equals("hasSavedToken", StringComparison.OrdinalIgnoreCase) &&
        (
        key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("cookie", StringComparison.OrdinalIgnoreCase));
}
