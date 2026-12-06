using System.Reflection;

namespace Unilens;

/// <summary>The version of this build.</summary>
internal static class BuildInfo
{
    /// <summary>The informational version without the source revision suffix, for example <c>0.1.0</c>.</summary>
    public static string Version { get; } = ReadVersion();

    /// <summary>
    /// Compares two version strings by their numeric parts (<c>0.10.0</c> &gt; <c>0.9.1</c>); a pre-release suffix sorts
    /// before the release. Returns a negative number when <paramref name="left"/> is older.
    /// </summary>
    public static int Compare(string left, string right)
    {
        (Version leftNumber, string leftSuffix) = Parse(left);
        (Version rightNumber, string rightSuffix) = Parse(right);
        int result = leftNumber.CompareTo(rightNumber);
        if (result != 0)
        {
            return result;
        }

        if (leftSuffix.Length == 0 || rightSuffix.Length == 0)
        {
            return rightSuffix.Length - leftSuffix.Length;
        }

        return string.CompareOrdinal(leftSuffix, rightSuffix);
    }

    private static (Version Number, string Suffix) Parse(string value)
    {
        string text = value.Split('+')[0];
        int dash = text.IndexOf('-', StringComparison.Ordinal);
        string number = dash >= 0 ? text[..dash] : text;
        string suffix = dash >= 0 ? text[(dash + 1)..] : string.Empty;
        return (System.Version.TryParse(number, out Version? parsed) ? parsed : new Version(0, 0), suffix);
    }

    private static string ReadVersion()
    {
        string? informational = typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return (informational ?? typeof(BuildInfo).Assembly.GetName().Version?.ToString() ?? "0.0.0").Split('+')[0];
    }
}
