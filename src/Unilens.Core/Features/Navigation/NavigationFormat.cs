using Unilens.Output;

namespace Unilens.Features.Navigation;

/// <summary>Small output helpers shared by the navigation services.</summary>
internal static class NavigationFormat
{
    /// <summary><c>1 file</c>, <c>3 files</c>.</summary>
    public static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>Appends <c>path:line:col  text  [notes]</c>, adding <c>generated</c> to the notes of a generated file.</summary>
    public static void AppendPlace(TextReport report, SourcePlace place, string? note = null, string indent = "")
    {
        string? fullNote = place.IsGenerated ? (note is null ? "generated" : note + ", generated") : note;
        report.Line(indent + place.Position + "  " + place.LineText + (fullNote is null ? string.Empty : $"  [{fullNote}]"));
    }
}
