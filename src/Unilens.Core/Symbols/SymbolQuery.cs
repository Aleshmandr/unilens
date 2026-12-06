using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Unilens.Symbols;

/// <summary>
/// How a tool addresses a symbol. Either <see cref="Symbol"/> (a name or documentation comment id) or a place in a file:
/// <see cref="File"/> + <see cref="Line"/> with <see cref="Column"/> or <see cref="Name"/>. <see cref="Kind"/> narrows
/// a name lookup.
/// </summary>
/// <param name="Symbol">
/// <c>Player</c>, <c>Player.TakeDamage</c>, <c>Game.Player.TakeDamage</c>, a generic name with or without arity
/// (<c>Pool&lt;T&gt;</c>, <c>Pool`1</c>), or a documentation comment id (<c>M:Game.Player.TakeDamage(System.Int32)</c>).
/// </param>
/// <param name="File">A file path, relative to the project root or absolute.</param>
/// <param name="Line">1-based line in <see cref="File"/>.</param>
/// <param name="Column">1-based column in <see cref="Line"/>.</param>
/// <param name="Name">The identifier on <see cref="Line"/> to use instead of a column.</param>
/// <param name="Kind">
/// Optional filter: <c>type</c>, <c>class</c>, <c>struct</c>, <c>interface</c>, <c>enum</c>, <c>delegate</c>,
/// <c>method</c>, <c>constructor</c>, <c>property</c>, <c>field</c>, <c>event</c>, <c>namespace</c>, or <c>member</c>.
/// </param>
public sealed record SymbolQuery(
    string? Symbol = null,
    string? File = null,
    int? Line = null,
    int? Column = null,
    string? Name = null,
    string? Kind = null)
{
    /// <summary>
    /// A query from tool arguments: blank strings count as absent, because agents often fill every optional argument with
    /// an empty string.
    /// </summary>
    public static SymbolQuery FromArguments(string? symbol, string? file, int? line, int? column, string? name, string? kind) =>
        new(Symbol: NullIfBlank(symbol), File: NullIfBlank(file), Line: line, Column: column, Name: NullIfBlank(name), Kind: NullIfBlank(kind));

    /// <summary>A query by name or documentation comment id.</summary>
    public static SymbolQuery ByName(string symbol, string? kind = null) => new(Symbol: symbol, Kind: kind);

    /// <summary>A query by position (1-based line and column).</summary>
    public static SymbolQuery ByPosition(string file, int line, int column) => new(File: file, Line: line, Column: column);

    /// <summary>A query by an identifier on a line (1-based line).</summary>
    public static SymbolQuery ByNameOnLine(string file, int line, string name) => new(File: file, Line: line, Name: name);

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>The outcome of resolving a <see cref="SymbolQuery"/>.</summary>
public abstract record SymbolResolution
{
    /// <summary>Exactly one symbol matched.</summary>
    /// <param name="Symbol">The symbol, from the compilation of <paramref name="Project"/>.</param>
    /// <param name="Project">The project whose compilation the symbol comes from (its declaring project when in source).</param>
    public sealed record Found(ISymbol Symbol, Project Project) : SymbolResolution;

    /// <summary>Several symbols matched; the caller lists them (with their documentation ids) and lets the agent pick.</summary>
    public sealed record Ambiguous(ImmutableArray<ISymbol> Candidates) : SymbolResolution;

    /// <summary>Nothing matched.</summary>
    /// <param name="Message">A short explanation for the agent.</param>
    /// <param name="Suggestions">Qualified names of similar symbols, possibly empty.</param>
    /// <param name="Note">
    /// A line after the suggestions, or <c>null</c>: why the symbol may exist anyway (scripts that are not loaded).
    /// </param>
    public sealed record NotFound(string Message, ImmutableArray<string> Suggestions, string? Note = null) : SymbolResolution;
}
