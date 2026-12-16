using System.Text;

namespace Kaleidoscope.Services.Database;

/// <summary>
/// Tells whether raw SQL typed into the developer SQL console might delete or change data, so the
/// console can require Ctrl+Click before running it. It leans towards "changes data": a statement
/// counts as read-only only when it is plainly a read (SELECT, VALUES, EXPLAIN, a WITH query that
/// does not write, or a PRAGMA that only reads). Anything else, including statements it does not
/// recognise, counts as changing data. Keywords inside comments, string literals and quoted
/// identifiers are ignored, and every statement of a multi-statement query is checked.
/// Dalamud-free so the test project can compile it.
/// </summary>
public static class RawSqlClassifier
{
    /// <summary>PRAGMAs that take an argument in parentheses but only read.</summary>
    private static readonly HashSet<string> ReadOnlyPragmaFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "table_info", "table_xinfo", "table_list", "index_info", "index_xinfo", "index_list",
        "foreign_key_list", "foreign_key_check", "integrity_check", "quick_check",
    };

    /// <summary>PRAGMAs that take no argument but still write to the database file.</summary>
    private static readonly HashSet<string> WritingPragmas = new(StringComparer.OrdinalIgnoreCase)
    {
        "optimize", "incremental_vacuum", "wal_checkpoint",
    };

    /// <summary>
    /// True when running <paramref name="sql"/> might delete or change data. Empty input (or input
    /// that is only comments) returns false.
    /// </summary>
    public static bool MayChangeData(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return false;

        foreach (var statement in StripCommentsAndLiterals(sql).Split(';'))
        {
            if (string.IsNullOrWhiteSpace(statement))
                continue;
            if (StatementMayChangeData(statement))
                return true;
        }
        return false;
    }

    private static bool StatementMayChangeData(string statement)
    {
        var words = Words(statement);
        if (words.Count == 0)
            return true; // Not empty, yet no keyword at all: unrecognised.

        switch (words[0].ToUpperInvariant())
        {
            case "SELECT":
            case "VALUES":
            case "EXPLAIN": // EXPLAIN only compiles the statement after it, never runs it.
                return false;
            case "WITH":
                return HasWriteKeyword(words);
            case "PRAGMA":
                return PragmaMayChangeData(statement);
            default:
                return true;
        }
    }

    /// <summary>True when a WITH query ends in INSERT, UPDATE, DELETE or REPLACE INTO.</summary>
    private static bool HasWriteKeyword(List<string> words)
    {
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (word.Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
                return true;

            // REPLACE is also the replace() string function; only REPLACE INTO writes.
            if (word.Equals("REPLACE", StringComparison.OrdinalIgnoreCase) &&
                i + 1 < words.Count && words[i + 1].Equals("INTO", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// PRAGMA [schema.]name reads; PRAGMA name = value and PRAGMA name(value) set, except for the
    /// read-only function-style PRAGMAs such as table_info(t).
    /// </summary>
    private static bool PragmaMayChangeData(string statement)
    {
        if (statement.Contains('='))
            return true;

        var i = SkipWhitespace(statement, statement.IndexOf("PRAGMA", StringComparison.OrdinalIgnoreCase) + "PRAGMA".Length);
        var name = ReadWord(statement, ref i);
        i = SkipWhitespace(statement, i);
        if (i < statement.Length && statement[i] == '.')
        {
            i = SkipWhitespace(statement, i + 1);
            name = ReadWord(statement, ref i);
            i = SkipWhitespace(statement, i);
        }

        if (name.Length == 0)
            return true;
        if (i >= statement.Length)
            return WritingPragmas.Contains(name);
        if (statement[i] == '(')
            return !ReadOnlyPragmaFunctions.Contains(name);
        return true;
    }

    /// <summary>
    /// Replaces comments with a space, string literals with 0 and quoted identifiers with x, so
    /// keywords, semicolons and parentheses inside them are not mistaken for SQL. An unterminated
    /// literal or comment runs to the end of the input, as SQLite would read it.
    /// </summary>
    private static string StripCommentsAndLiterals(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                var end = sql.IndexOf('\n', i);
                i = end < 0 ? sql.Length : end;
                sb.Append(' ');
            }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 2;
                sb.Append(' ');
            }
            else if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(sql, i + 1, c == '[' ? ']' : c);
                sb.Append(c == '\'' ? " 0 " : " x ");
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    /// <summary>Returns the index just past the closing quote. A doubled quote is an escaped quote.</summary>
    private static int SkipQuoted(string sql, int i, char close)
    {
        while (i < sql.Length)
        {
            if (sql[i] == close)
            {
                if (close != ']' && i + 1 < sql.Length && sql[i + 1] == close)
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }
        return sql.Length;
    }

    private static List<string> Words(string statement)
    {
        var words = new List<string>();
        var i = 0;
        while (i < statement.Length)
        {
            if (IsWordChar(statement[i]))
                words.Add(ReadWord(statement, ref i));
            else
                i++;
        }
        return words;
    }

    private static string ReadWord(string s, ref int i)
    {
        var start = i;
        while (i < s.Length && IsWordChar(s[i]))
            i++;
        return s[start..i];
    }

    private static int SkipWhitespace(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i]))
            i++;
        return i;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
