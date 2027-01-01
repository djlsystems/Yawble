namespace Yawble.Core.Integrations;

/// <summary>
/// Whether an expression gh runs on a response (--jq, --template) is known to be harmless: every function, keyword and variable in it is on
/// a list here. Not a full parser: it splits the text into words and refuses whatever it cannot read, so an unsure answer is always no.
/// What must never pass is a read of the person's environment (env, $ENV), which would print their sign-ins.
/// </summary>
public static class GhExpressions
{
    private const int MaxLength = 4000, MaxDepth = 16;

    private enum Kind { Word, Variable, Field, Text, Number, Format, Op }

    private readonly record struct Token(Kind Kind, string Text);

    /// <summary>jq keywords that start no function of the expression's own and load nothing (so not def, import, include).</summary>
    private static readonly HashSet<string> JqKeywords = new(StringComparer.Ordinal)
    {
        "if", "then", "elif", "else", "end", "and", "or", "as", "reduce", "foreach", "try", "catch", "label", "break", "true", "false", "null",
    };

    /// <summary>
    /// jq functions that only work on the response. Left out on purpose: env, input, inputs, debug, stderr, input_filename, halt, halt_error, builtins,
    /// modulemeta, get_search_list, and the endless ones (repeat, while, until, range, recurse, combinations).
    /// </summary>
    private static readonly HashSet<string> JqFunctions = new(StringComparer.Ordinal)
    {
        "abs", "add", "all", "any", "arrays", "ascii_downcase", "ascii_upcase", "booleans", "bsearch", "capture", "ceil", "contains", "del", "delpaths",
        "empty", "endswith", "error", "explode", "fabs", "first", "flatten", "floor", "from_entries", "fromdate", "fromdateiso8601", "fromjson", "getpath",
        "gmtime", "group_by", "gsub", "has", "implode", "in", "IN", "INDEX", "index", "indices", "inside", "isempty", "iterables", "join", "keys",
        "keys_unsorted", "last", "length", "limit", "ltrim", "ltrimstr", "map", "map_values", "match", "max", "max_by", "min", "min_by", "mktime", "not",
        "now", "nth", "nulls", "numbers", "objects", "path", "paths", "pick", "reverse", "rindex", "round", "rtrim", "rtrimstr", "scalars", "scan", "select",
        "setpath", "skip", "sort", "sort_by", "split", "splits", "sqrt", "startswith", "strftime", "strings", "strptime", "sub", "test", "to_entries",
        "toboolean", "todate", "todateiso8601", "tojson", "tonumber", "tostring", "transpose", "trim", "trimstr", "trunc", "type", "unique", "unique_by",
        "utf8bytelength", "values", "walk", "with_entries",
    };

    private static readonly HashSet<string> JqFormats = new(StringComparer.Ordinal)
    {
        "@text", "@json", "@html", "@uri", "@urid", "@csv", "@tsv", "@sh", "@base64", "@base64d",
    };

    /// <summary>Go template keywords and functions, and gh's own, that only work on the response (not call, define, template, block, hyperlink).</summary>
    private static readonly HashSet<string> TemplateWords = new(StringComparer.Ordinal)
    {
        "range", "if", "else", "end", "with", "break", "continue", "nil", "true", "false",
        "and", "or", "not", "eq", "ne", "lt", "le", "gt", "ge", "len", "index", "slice", "print", "printf", "println", "html", "js", "urlquery",
        "autocolor", "color", "join", "pluck", "tablerow", "tablerender", "timeago", "timefmt", "truncate",
        "contains", "hasPrefix", "hasSuffix", "regexMatch", "replace",
    };

    private static bool IsBlank(char c) => c is ' ' or '\t' or '\r' or '\n';
    private static bool StartsWord(char c) => char.IsAsciiLetter(c) || c == '_';
    private static bool InWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    /// <summary>The word at <paramref name="at"/> ("" when none starts there), moving past it.</summary>
    private static string WordAt(string s, ref int at)
    {
        var start = at;
        if (at < s.Length && StartsWord(s[at])) while (at < s.Length && InWord(s[at])) at++;
        return s[start..at];
    }

    private static string NumberAt(string s, ref int at)
    {
        var start = at;
        while (at < s.Length && (char.IsAsciiDigit(s[at]) || s[at] == '.')) at++;
        return s[start..at];
    }

    // ------------------------------------------------------------------ jq

    /// <summary>Whether every function and variable of a jq expression, those inside a string's \( ) too, is a known harmless one.</summary>
    public static bool JqIsHarmless(string expression)
    {
        if (expression.Length > MaxLength) return false;
        var tokens = new List<Token>();
        var at = 0;
        if (!ReadJq(expression, ref at, inText: false, tokens, 0) || tokens.Count == 0) return false;

        var bound = JqBound(tokens);
        var open = new Stack<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var before = i > 0 && tokens[i - 1].Kind == Kind.Op ? tokens[i - 1].Text : "";
            switch (t.Kind)
            {
                case Kind.Op when t.Text is "(" or "[" or "{":
                    open.Push(t.Text);
                    break;
                case Kind.Op when t.Text is ")" or "]" or "}":
                    if (!open.TryPop(out var opened) || opened != (t.Text switch { ")" => "(", "]" => "[", _ => "{" })) return false;
                    break;
                case Kind.Variable:
                    if (t.Text == "ENV" || t.Text.StartsWith("__", StringComparison.Ordinal) || !bound.Contains(t.Text)) return false;
                    break;
                case Kind.Format:
                    if (!JqFormats.Contains(t.Text)) return false;
                    break;
                case Kind.Word:
                    // a name right after { or , directly inside an object is a key ({env} is {env: .env}), not a function
                    if (open.TryPeek(out var inside) && inside == "{" && before is "{" or ",") break;
                    if (t.Text == "if") open.Push("if"); // its branches may hold a ',' even directly inside an object
                    else if (t.Text == "end" && (!open.TryPop(out var started) || started != "if")) return false;
                    if (!JqKeywords.Contains(t.Text) && !JqFunctions.Contains(t.Text)) return false;
                    break;
            }
        }
        return open.Count == 0;
    }

    /// <summary>The variables the expression itself binds: those of a pattern after "as", and a label's.</summary>
    private static HashSet<string> JqBound(List<Token> tokens)
    {
        var bound = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] is { Kind: Kind.Word, Text: "label" } && i + 1 < tokens.Count && tokens[i + 1].Kind == Kind.Variable) bound.Add(tokens[i + 1].Text);
            if (tokens[i] is not { Kind: Kind.Word, Text: "as" }) continue;
            var depth = 0;
            for (var j = i + 1; j < tokens.Count; j++)
            {
                var t = tokens[j];
                if (t.Kind == Kind.Variable) bound.Add(t.Text);
                if (t.Kind != Kind.Op) continue;
                if (depth == 0 && t.Text is "|" or "(") break; // the pattern's end: "as $x | ...", "reduce .[] as $x (...)"
                if (t.Text is "[" or "{" or "(") depth++;
                else if (t.Text is "]" or "}" or ")") depth--;
            }
        }
        return bound;
    }

    /// <summary>Splits jq text into tokens from <paramref name="at"/>: to the end, or inside a string's \( ) past its closing parenthesis.</summary>
    private static bool ReadJq(string s, ref int at, bool inText, List<Token> tokens, int depth)
    {
        if (depth > MaxDepth) return false;
        var parentheses = 0;
        while (at < s.Length)
        {
            var c = s[at];
            var next = at + 1 < s.Length ? s[at + 1] : '\0';
            if (IsBlank(c)) { at++; continue; }
            if (c == '"')
            {
                if (!ReadJqText(s, ref at, tokens, depth)) return false;
            }
            else if (StartsWord(c)) tokens.Add(new Token(Kind.Word, WordAt(s, ref at)));
            else if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(next))) tokens.Add(new Token(Kind.Number, NumberAt(s, ref at)));
            else if (c is '$' or '@')
            {
                at++;
                var name = WordAt(s, ref at);
                if (name.Length == 0) return false;
                tokens.Add(c == '$' ? new Token(Kind.Variable, name) : new Token(Kind.Format, "@" + name));
            }
            else if (c == '.' && next == '.')
            {
                tokens.Add(new Token(Kind.Op, ".."));
                at += 2;
            }
            else if (c == '.' && StartsWord(next))
            {
                at++;
                tokens.Add(new Token(Kind.Field, WordAt(s, ref at)));
            }
            else if (c == ':' && next == ':') return false; // a module's function or variable
            else if (".|,:;?+-*/%=<>!()[]{}".Contains(c))
            {
                tokens.Add(new Token(Kind.Op, c.ToString()));
                at++;
                if (c == '(') parentheses++;
                else if (c == ')' && --parentheses < 0) return inText;
            }
            else return false; // a comment, a backslash, anything else
        }
        return !inText && parentheses == 0;
    }

    private static bool ReadJqText(string s, ref int at, List<Token> tokens, int depth)
    {
        tokens.Add(new Token(Kind.Text, ""));
        at++;
        while (at < s.Length)
        {
            if (s[at] == '"') { at++; return true; }
            if (s[at] != '\\') { at++; continue; }
            var interpolates = at + 1 < s.Length && s[at + 1] == '(';
            at += 2;
            if (!interpolates) continue;
            tokens.Add(new Token(Kind.Op, "("));
            if (!ReadJq(s, ref at, inText: true, tokens, depth + 1)) return false;
        }
        return false;
    }

    // ------------------------------------------------------------------ Go templates

    /// <summary>Whether every function and variable of a Go template is a known harmless one.</summary>
    public static bool TemplateIsHarmless(string template)
    {
        if (template.Length is 0 or > MaxLength) return false;
        var tokens = new List<Token>();
        for (var at = template.IndexOf("{{", StringComparison.Ordinal); at >= 0; at = template.IndexOf("{{", at, StringComparison.Ordinal))
        {
            at += 2;
            if (!ReadAction(template, ref at, tokens)) return false;
        }
        var declared = new HashSet<string>(StringComparer.Ordinal) { "" }; // "$" itself: the response
        for (var i = 1; i + 1 < tokens.Count; i++)
        {
            if (tokens[i] is not { Kind: Kind.Op, Text: ":" } || tokens[i + 1] is not { Kind: Kind.Op, Text: "=" } || tokens[i - 1].Kind != Kind.Variable) continue;
            declared.Add(tokens[i - 1].Text);
            if (i >= 3 && tokens[i - 2] is { Kind: Kind.Op, Text: "," } && tokens[i - 3].Kind == Kind.Variable) declared.Add(tokens[i - 3].Text);
        }
        return tokens.All(t => t.Kind switch { Kind.Word => TemplateWords.Contains(t.Text), Kind.Variable => declared.Contains(t.Text), _ => true });
    }

    /// <summary>Splits one {{ }} action into tokens, moving past its end.</summary>
    private static bool ReadAction(string s, ref int at, List<Token> tokens)
    {
        while (at < s.Length)
        {
            var c = s[at];
            var next = at + 1 < s.Length ? s[at + 1] : '\0';
            if (c == '}' && next == '}') { at += 2; return true; }
            if (IsBlank(c)) { at++; continue; }
            if (c is '"' or '`')
            {
                at++;
                while (at < s.Length && s[at] != c) at += c == '"' && s[at] == '\\' ? 2 : 1;
                if (at >= s.Length) return false;
                at++;
                tokens.Add(new Token(Kind.Text, ""));
            }
            else if (StartsWord(c)) tokens.Add(new Token(Kind.Word, WordAt(s, ref at)));
            else if (char.IsAsciiDigit(c)) tokens.Add(new Token(Kind.Number, NumberAt(s, ref at)));
            else if (c == '$')
            {
                at++;
                tokens.Add(new Token(Kind.Variable, WordAt(s, ref at)));
            }
            else if (c == '.' && StartsWord(next))
            {
                at++;
                tokens.Add(new Token(Kind.Field, WordAt(s, ref at)));
            }
            else if (".|()=:,-".Contains(c))
            {
                tokens.Add(new Token(Kind.Op, c.ToString()));
                at++;
            }
            else return false; // a comment, a character constant, anything else
        }
        return false;
    }
}
