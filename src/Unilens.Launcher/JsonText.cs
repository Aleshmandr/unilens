using System.Text;

namespace Unilens.Launcher;

/// <summary>The little JSON the stand-in server needs, with the same rules as the sh launcher's <c>member</c>.</summary>
internal static class JsonText
{
    /// <summary>
    /// The value of member <paramref name="name"/> of the JSON object <paramref name="text"/>, as JSON text, or an
    /// empty string. Only the object's own members count, never those of an object inside it, such as the arguments
    /// of a tool call.
    /// </summary>
    public static string Member(string name, string text)
    {
        string want = "\"" + name + "\"";
        Scanner scanner = new(text);
        scanner.SkipSpace();
        if (scanner.Current != '{')
        {
            return string.Empty;
        }

        scanner.Position++;
        while (true)
        {
            scanner.SkipSpace();
            if (scanner.Current != '"')
            {
                return string.Empty;
            }

            int start = scanner.Position;
            scanner.SkipString();
            string key = scanner.Text(start);
            scanner.SkipSpace();
            if (scanner.Current != ':')
            {
                return string.Empty;
            }

            scanner.Position++;
            scanner.SkipSpace();
            start = scanner.Position;
            scanner.SkipValue();
            if (key == want)
            {
                return scanner.Text(start);
            }

            scanner.SkipSpace();
            if (scanner.Current != ',')
            {
                return string.Empty;
            }

            scanner.Position++;
        }
    }

    /// <summary>
    /// <paramref name="text"/> as the inside of a JSON string: tabs and carriage returns as spaces, other control
    /// characters dropped, line breaks as <c>\n</c>, trailing line breaks dropped.
    /// </summary>
    public static string Escape(string text)
    {
        StringBuilder escaped = new(text.Length + 16);
        foreach (char c in text.TrimEnd('\n'))
        {
            switch (c)
            {
                case '\t' or '\r':
                    escaped.Append(' ');
                    break;
                case '\n':
                    escaped.Append("\\n");
                    break;
                case '\\':
                    escaped.Append("\\\\");
                    break;
                case '"':
                    escaped.Append("\\\"");
                    break;
                case < ' ':
                    break;
                default:
                    escaped.Append(c);
                    break;
            }
        }

        return escaped.ToString();
    }

    private sealed class Scanner(string text)
    {
        private readonly string _text = text;

        public int Position { get; set; }

        public char Current => Position < _text.Length ? _text[Position] : '\0';

        public string Text(int start) => _text.Substring(start, System.Math.Min(Position, _text.Length) - start);

        public void SkipSpace()
        {
            while (Position < _text.Length && Current is ' ' or '\t' or '\r')
            {
                Position++;
            }
        }

        public void SkipString()
        {
            for (Position++; Position < _text.Length; Position++)
            {
                char c = _text[Position];
                if (c == '\\')
                {
                    Position++;
                }
                else if (c == '"')
                {
                    Position++;
                    return;
                }
            }
        }

        public void SkipValue()
        {
            char c = Current;
            if (c == '"')
            {
                SkipString();
                return;
            }

            if (c != '{' && c != '[')
            {
                while (Position < _text.Length && Current is not (',' or '}' or ']' or ' ' or '\t' or '\r'))
                {
                    Position++;
                }

                return;
            }

            int depth = 0;
            while (Position < _text.Length)
            {
                c = _text[Position];
                if (c == '"')
                {
                    SkipString();
                    continue;
                }

                if (c is '{' or '[')
                {
                    depth++;
                }
                else if (c is '}' or ']' && --depth == 0)
                {
                    Position++;
                    return;
                }

                Position++;
            }
        }
    }
}
