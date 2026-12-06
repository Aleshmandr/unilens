namespace Unilens.Features.Navigation;

/// <summary>
/// Ranks a declared name against a search pattern, best first: exact, exact ignoring case, prefix, prefix ignoring case,
/// camel humps from the first word (<c>GSys</c> or <c>gasy</c> for <c>GameplaySystem</c>), camel humps from a later word,
/// substring ignoring case. <c>null</c> when the name does not match.
/// </summary>
public static class NameMatcher
{
    /// <summary>The rank of a match: lower is better; <c>null</c> for no match.</summary>
    public static int? Rank(string name, string pattern)
    {
        if (pattern.Length == 0)
        {
            return null;
        }

        if (string.Equals(name, pattern, StringComparison.Ordinal))
        {
            return 0;
        }

        if (string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (name.StartsWith(pattern, StringComparison.Ordinal))
        {
            return 2;
        }

        if (name.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        List<string> words = SplitWords(name);
        if (words.Count > 1)
        {
            if (MatchesHumps(words, 0, pattern, 0, firstWordOnly: true))
            {
                return 4;
            }

            for (int start = 1; start < words.Count; start++)
            {
                if (MatchesHumps(words, start, pattern, 0, firstWordOnly: true))
                {
                    return 5;
                }
            }
        }

        return name.Contains(pattern, StringComparison.OrdinalIgnoreCase) ? 6 : null;
    }

    /// <summary>
    /// The words of an identifier: <c>GameplaySystem</c> → <c>Gameplay</c>, <c>System</c>; <c>UIFrame</c> →
    /// <c>UI</c>, <c>Frame</c>; <c>max_health2</c> → <c>max</c>, <c>health</c>, <c>2</c>.
    /// </summary>
    public static List<string> SplitWords(string name)
    {
        List<string> words = [];
        int start = -1;
        for (int index = 0; index < name.Length; index++)
        {
            char character = name[index];
            if (!char.IsLetterOrDigit(character))
            {
                if (start >= 0)
                {
                    words.Add(name[start..index]);
                }

                start = -1;
                continue;
            }

            if (start < 0)
            {
                start = index;
                continue;
            }

            char previous = name[index - 1];
            bool boundary = (char.IsUpper(character) && (char.IsLower(previous) || char.IsDigit(previous)))
                || (char.IsUpper(character) && char.IsUpper(previous) && index + 1 < name.Length && char.IsLower(name[index + 1]))
                || (char.IsDigit(character) != char.IsDigit(previous));
            if (boundary)
            {
                words.Add(name[start..index]);
                start = index;
            }
        }

        if (start >= 0)
        {
            words.Add(name[start..]);
        }

        return words;
    }

    /// <summary>
    /// Whether the rest of the pattern is a sequence of non-empty word prefixes (ignoring case), each from a later word
    /// than the one before. With <paramref name="firstWordOnly"/> the next prefix must come from word <paramref name="word"/>.
    /// </summary>
    private static bool MatchesHumps(List<string> words, int word, string pattern, int position, bool firstWordOnly)
    {
        if (position == pattern.Length)
        {
            return true;
        }

        int last = firstWordOnly ? Math.Min(word, words.Count - 1) : words.Count - 1;
        for (int candidate = word; candidate <= last; candidate++)
        {
            string text = words[candidate];
            int length = 0;
            while (length < text.Length && position + length < pattern.Length
                && char.ToLowerInvariant(text[length]) == char.ToLowerInvariant(pattern[position + length]))
            {
                length++;
                if (MatchesHumps(words, candidate + 1, pattern, position + length, firstWordOnly: false))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
