using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// Every property a tool's schema advertises is read by that tool's executor. An advertised key nothing reads
/// is a lie to the agent: the call succeeds and the value is silently dropped (sourceClipId, inspect_media.overview).
/// <para>
/// A source scan, per tool: the tool's <c>case "&lt;tool&gt;":</c> arm in <c>ToolExecutor.ExecuteCore</c>, plus the
/// bodies of the src/Temno.Mcp methods it calls by name (bounded depth) that take a System.Text.Json parameter, must
/// name the key as a string literal in a read position: an indexer <c>["key"]</c> that is not a dictionary write, a
/// call argument, a collection element, or a pattern (<c>case "key"</c>, <c>== "key"</c>). Answer builders that take
/// only the project model are not followed, since the keys they name are output fields. Keys listed in a collection
/// that exists to refuse them (<see cref="RefusalCollections"/>) do not count.
/// </para>
/// <para>
/// Known limit: a nested property is matched by its leaf name, so a read of the same name elsewhere
/// in the tool satisfies it (<c>import_media.source.path</c> and the legacy top-level <c>path</c>). Telling the
/// receivers apart would need a C# parse, not a text scan.
/// </para>
/// </summary>
public sealed partial class McpSchemaConformanceTests
{
    /// <summary>
    /// Declared keys knowingly unread until their package closes. Only add an entry with the package that will read
    /// it; an entry whose key is read, or no longer declared, fails <see cref="TemporaryAllowlist_IsStillNeeded"/>.
    /// </summary>
    private static readonly Dictionary<string, string> TemporarilyUnread = new(StringComparer.Ordinal)
    {
        ["export_project.preset"] = "platform export presets (planned)",
    };

    /// <summary>Collections that list keys in order to refuse them (hosted quotes bind them at quote time).</summary>
    private static readonly HashSet<string> RefusalCollections = new(StringComparer.Ordinal)
    {
        "MediaLegacyArgs",
    };

    /// <summary>Never followed: they dispatch to every tool, so following them would make every key look read.</summary>
    private static readonly HashSet<string> Dispatchers = new(StringComparer.Ordinal) { "Execute", "ExecuteCore" };

    private const int MaxCallDepth = 6;

    private static readonly Lazy<SourceIndex> Sources = new(SourceIndex.Load);

    [Fact]
    public void EveryDeclaredProperty_IsReadByItsTool()
    {
        var unread = new List<string>();
        foreach (var (tool, path, key) in DeclaredProperties())
        {
            if (TemporarilyUnread.ContainsKey(tool + "." + path)) continue;
            if (!Sources.Value.ReadKeys(tool).Contains(key))
                unread.Add($"{tool}.{path}");
        }

        Assert.True(unread.Count == 0,
            "These schema properties are advertised but never read by their tool's executor, so the agent's value is "
            + "silently dropped. Read and validate each one, or remove it from the schema (keep it only if the Mac reads "
            + "it too):\n  " + string.Join("\n  ", unread));
    }

    [Fact]
    public void TemporaryAllowlist_IsStillNeeded()
    {
        var declared = DeclaredProperties()
            .DistinctBy(p => p.Tool + "." + p.Path)
            .ToDictionary(p => p.Tool + "." + p.Path, p => p, StringComparer.Ordinal);
        var stale = new List<string>();
        foreach (var (entry, package) in TemporarilyUnread)
        {
            if (!declared.TryGetValue(entry, out var property))
                stale.Add($"{entry} ({package}) is no longer declared in the schema; remove it from the allowlist.");
            else if (Sources.Value.ReadKeys(property.Tool).Contains(property.Key))
                stale.Add($"{entry} ({package}) is read now; remove it from the allowlist.");
        }

        Assert.True(stale.Count == 0, string.Join("\n", stale));
    }

    [Fact]
    public void EveryImplementedTool_HasAnExecutorArm()
    {
        var missing = ImplementedSchemaTools()
            .Select(t => t.Name)
            .Where(name => !Sources.Value.HasArm(name))
            .ToList();
        Assert.True(missing.Count == 0, "No case arm in ToolExecutor.ExecuteCore for: " + string.Join(", ", missing));
    }

    [Fact]
    public void RefusalCollections_AreDeclaredFields()
    {
        var unknown = RefusalCollections.Where(name => !Sources.Value.Fields.ContainsKey(name)).ToList();
        Assert.True(unknown.Count == 0, "Refusal collections not declared in src/Temno.Mcp: " + string.Join(", ", unknown));
    }

    // The scan's own rules, on a small source, so a regression in the scanner cannot pass the real check vacuously.
    [Fact]
    public void Scanner_CountsReadsButNotWritesOrRefusals()
    {
        const string source = """
            public static partial class ToolExecutor
            {
                private static readonly HashSet<string> MediaLegacyArgs = new() { "refused" };
                private static readonly string[] AllowedKeys = ["fromField"];
                private static ToolCallResult ExecuteCore(string name, JsonObject args)
                {
                    switch (name)
                    {
                        case "demo":
                            return Success(Demo(args));
                    }
                }
                private static object Demo(JsonObject args)
                {
                    var a = args["indexed"]?.GetValue<string>();
                    var row = new Dictionary<string, object> { ["written"] = 1 };
                    row["writtenToo"] = a;
                    Helper(args, "argument");
                    foreach (var key in MediaLegacyArgs) _ = args[key];
                    foreach (var key in AllowedKeys) _ = args[key];
                    var label = $"{a} {Inner(args, "interpolated")}";
                    _ = Answer(1);
                    return "returned";
                }
                private static void Helper(JsonObject args, string key) => _ = args[key];
                private static string Inner(JsonObject args, string key) => args[key]?.GetValue<string>() switch { "pattern" => key, _ => "" };
                private static object Answer(int clip) => new[] { "answerField" };
                // args["commented"]
            }
            """;
        var index = SourceIndex.FromSources([("Demo.cs", source)]);
        var read = index.ReadKeys("demo");

        Assert.Contains("indexed", read);
        Assert.Contains("argument", read);
        Assert.Contains("interpolated", read);
        Assert.Contains("pattern", read);
        Assert.Contains("fromField", read);
        Assert.DoesNotContain("written", read);
        Assert.DoesNotContain("writtenToo", read);
        Assert.DoesNotContain("refused", read);
        Assert.DoesNotContain("returned", read);
        Assert.DoesNotContain("commented", read);
        Assert.DoesNotContain("answerField", read);
    }

    private static IEnumerable<McpTool> ImplementedSchemaTools()
        => McpToolRegistry.Tools.Where(t => ToolExecutor.ImplementedTools.Contains(t.Name));

    private static List<(string Tool, string Path, string Key)> DeclaredProperties()
    {
        var found = new List<(string, string, string)>();
        foreach (var tool in ImplementedSchemaTools())
            Walk(tool.Name, tool.InputSchema, "");
        return found;

        void Walk(string tool, JsonNode? node, string prefix)
        {
            if (node is not JsonObject schema) return;
            if (schema["properties"] is JsonObject properties)
            {
                foreach (var (key, child) in properties)
                {
                    var path = prefix + key;
                    found.Add((tool, path, key));
                    Walk(tool, child, path + ".");
                }
            }
            if (schema["items"] is JsonObject items)
                Walk(tool, items, prefix.Length == 0 ? prefix : prefix.TrimEnd('.') + "[].");
            foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
            {
                if (schema[keyword] is JsonArray branches)
                    foreach (var branch in branches)
                        Walk(tool, branch, prefix);
            }
        }
    }

    private sealed record Literal(int Start, int End, string Value);

    /// <param name="TakesJson">A method whose parameters include a System.Text.Json type: only such a method can be
    /// handed the arguments (or part of them) to read. Answer builders take the project model instead, and the keys
    /// they name are output fields, not reads. Field initializers and case arms count as taking JSON.</param>
    private sealed record Body(string File, string Code, List<Literal> Literals, int Start, int End, bool TakesJson = true);

    /// <summary>The src/Temno.Mcp sources, lexed once: method and field bodies by name, and each tool's case arm.</summary>
    private sealed class SourceIndex
    {
        private readonly Dictionary<string, List<Body>> _methods = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Body> _arms = new(StringComparer.Ordinal);
        private readonly HashSet<string> _classes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _readKeys = new(StringComparer.Ordinal);

        public Dictionary<string, List<Body>> Fields { get; } = new(StringComparer.Ordinal);

        public static SourceIndex Load()
        {
            var root = McpSourceRoot();
            return FromSources(Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => (Path.GetFileName(f), File.ReadAllText(f))));
        }

        public static SourceIndex FromSources(IEnumerable<(string File, string Text)> sources)
        {
            var index = new SourceIndex();
            foreach (var (file, raw) in sources)
                index.Add(file, raw.Replace("\r\n", "\n"));
            return index;
        }

        public bool HasArm(string tool) => _arms.ContainsKey(tool);

        public HashSet<string> ReadKeys(string tool)
        {
            if (_readKeys.TryGetValue(tool, out var cached)) return cached;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (_arms.TryGetValue(tool, out var arm))
            {
                var seen = new HashSet<Body>(ReferenceEqualityComparer.Instance);
                var frontier = new List<Body> { arm };
                seen.Add(arm);
                for (var depth = 0; depth <= MaxCallDepth && frontier.Count > 0; depth++)
                {
                    var next = new List<Body>();
                    foreach (var body in frontier)
                    {
                        CollectReads(body, keys);
                        foreach (var (name, isCall) in References(body))
                        {
                            if (Dispatchers.Contains(name)) continue;
                            var targets = isCall && _methods.TryGetValue(name, out var methods) ? methods
                                : !RefusalCollections.Contains(name) && Fields.TryGetValue(name, out var fields) ? fields
                                : null;
                            if (targets is null) continue;
                            foreach (var target in targets)
                                if (target.TakesJson && seen.Add(target)) next.Add(target);
                        }
                    }
                    frontier = next;
                }
            }
            _readKeys[tool] = keys;
            return keys;
        }

        private void Add(string file, string text)
        {
            var (code, literals) = Lex(text);
            foreach (Match m in ClassDeclaration().Matches(code))
                _classes.Add(m.Groups["name"].Value);

            foreach (Match m in MethodDeclaration().Matches(code))
            {
                var open = m.Index + m.Length - 1;
                var close = Matching(code, open);
                if (close < 0) continue;
                var bodyEnd = BodyEnd(code, close + 1);
                if (bodyEnd < 0) continue;
                var takesJson = code[(open + 1)..close].Contains("Json", StringComparison.Ordinal);
                AddTo(_methods, m.Groups["name"].Value, new Body(file, code, literals, close + 1, bodyEnd, takesJson));
            }

            foreach (Match m in FieldDeclaration().Matches(code))
            {
                var end = StatementEnd(code, m.Index + m.Length);
                if (end > 0)
                    AddTo(Fields, m.Groups["name"].Value, new Body(file, code, literals, m.Index + m.Length, end));
            }

            // ExecuteCore's arms: each `case "<tool>":` label, up to the next label or default. Stacked labels share
            // the arm that follows the last of them.
            foreach (var executeCore in _methods.GetValueOrDefault("ExecuteCore", []).Where(b => b.File == file))
            {
                var labels = literals
                    .Where(l => l.Start >= executeCore.Start && l.End <= executeCore.End
                        && PrecedingWord(code, l.Start) == "case" && NextChar(code, l.End) == ':')
                    .ToList();
                for (var i = 0; i < labels.Count; i++)
                {
                    var armStart = code.IndexOf(':', labels[i].End) + 1;
                    var armEnd = i + 1 < labels.Count ? labels[i + 1].Start : executeCore.End;
                    var defaultAt = code.IndexOf("default:", armStart, armEnd - armStart, StringComparison.Ordinal);
                    if (defaultAt >= 0) armEnd = defaultAt;
                    var j = i;
                    while (j + 1 < labels.Count && code[armStart..labels[j + 1].Start].Trim().Length <= "case".Length)
                    {
                        j++;
                        armStart = code.IndexOf(':', labels[j].End) + 1;
                        armEnd = j + 1 < labels.Count ? labels[j + 1].Start : executeCore.End;
                        defaultAt = code.IndexOf("default:", armStart, armEnd - armStart, StringComparison.Ordinal);
                        if (defaultAt >= 0) armEnd = defaultAt;
                    }
                    _arms[labels[i].Value] = new Body(file, code, literals, armStart, armEnd);
                }
            }
        }

        private static void AddTo(Dictionary<string, List<Body>> map, string name, Body body)
        {
            if (!map.TryGetValue(name, out var list)) map[name] = list = [];
            list.Add(body);
        }

        /// <summary>
        /// Names this body can reach: unqualified identifiers, and members qualified by a class declared in
        /// src/Temno.Mcp; a member of another receiver (session.Undo, list.Add) is not followed. IsCall marks a call or
        /// a method group, which may name a method; any other use can only name a field.
        /// </summary>
        private IEnumerable<(string Name, bool IsCall)> References(Body body)
        {
            var text = body.Code[body.Start..body.End];
            foreach (Match m in Identifier().Matches(text))
            {
                var at = m.Index;
                var before = at - 1;
                while (before >= 0 && char.IsWhiteSpace(text[before])) before--;
                var after = at + m.Length;
                while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
                var next = after < text.Length ? text[after] : '\0';
                var prev = before >= 0 ? text[before] : '\0';
                // A call (Name( or Name<T>() or a method group passed as an argument (Where(IsPending)). A tuple
                // element, named argument or property of the same name (Start, End) is not a reference to the method.
                var isCall = (next is '(' or '<' || prev is '(' or ',' && next is ')' or ',')
                    && PrecedingWord(text, at) != "new";
                if (!isCall && !Fields.ContainsKey(m.Value)) continue;
                if (before >= 0 && text[before] == '.')
                {
                    var receiverEnd = before - 1;
                    while (receiverEnd >= 0 && char.IsWhiteSpace(text[receiverEnd])) receiverEnd--;
                    var receiverStart = receiverEnd;
                    while (receiverStart >= 0 && (char.IsLetterOrDigit(text[receiverStart]) || text[receiverStart] == '_')) receiverStart--;
                    var receiver = text[(receiverStart + 1)..(receiverEnd + 1)];
                    if (!_classes.Contains(receiver)) continue;
                }
                yield return (m.Value, isCall);
            }
        }

        private static void CollectReads(Body body, HashSet<string> keys)
        {
            var code = body.Code;
            foreach (var literal in body.Literals)
            {
                if (literal.Start < body.Start || literal.End > body.End) continue;
                if (IsReadPosition(code, literal)) keys.Add(literal.Value);
            }
        }

        private static bool IsReadPosition(string code, Literal literal)
        {
            var prevAt = literal.Start - 1;
            while (prevAt >= 0 && char.IsWhiteSpace(code[prevAt])) prevAt--;
            var prev = prevAt >= 0 ? code[prevAt] : '\0';
            var nextAt = literal.End;
            while (nextAt < code.Length && char.IsWhiteSpace(code[nextAt])) nextAt++;
            var next = nextAt < code.Length ? code[nextAt] : '\0';

            if (prev == '[')
            {
                if (next != ']') return true;
                // ["key"] = value writes a dictionary entry; ["key"] == x and a plain ["key"] read it.
                var after = nextAt + 1;
                while (after < code.Length && char.IsWhiteSpace(code[after])) after++;
                return !(after < code.Length && code[after] == '=' && (after + 1 >= code.Length || code[after + 1] != '=' && code[after + 1] != '>'));
            }
            if (prev is '(' or ',' or '{')
                return true;
            if (prev == '=' && prevAt > 0 && code[prevAt - 1] is '=' or '!')
                return true;
            if (next == '=' && nextAt + 1 < code.Length && code[nextAt + 1] == '=')
                return true;
            if (next == '!' && nextAt + 1 < code.Length && code[nextAt + 1] == '=')
                return true;
            return PrecedingWord(code, literal.Start) is "case" or "is" or "or" or "and" or "not";
        }

        private static string PrecedingWord(string code, int position)
        {
            var end = position - 1;
            while (end >= 0 && char.IsWhiteSpace(code[end])) end--;
            var start = end;
            while (start >= 0 && char.IsLetter(code[start])) start--;
            return code[(start + 1)..(end + 1)];
        }

        private static char NextChar(string code, int position)
        {
            while (position < code.Length && char.IsWhiteSpace(code[position])) position++;
            return position < code.Length ? code[position] : '\0';
        }

        /// <summary>Index of the bracket closing the one at <paramref name="open"/>, or -1.</summary>
        private static int Matching(string code, int open)
        {
            var depth = 0;
            for (var i = open; i < code.Length; i++)
            {
                if (code[i] is '(' or '[' or '{') depth++;
                else if (code[i] is ')' or ']' or '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        /// <summary>After a parameter list: the end of a block body or an expression body, or -1 for none.</summary>
        private static int BodyEnd(string code, int position)
        {
            for (var i = position; i < code.Length; i++)
            {
                if (code[i] == '{') return Matching(code, i) + 1;
                if (code[i] == '=' && i + 1 < code.Length && code[i + 1] == '>') return StatementEnd(code, i + 2);
                if (code[i] == ';') return -1;
            }
            return -1;
        }

        /// <summary>The <c>;</c> ending the statement that continues at <paramref name="position"/>, at depth 0.</summary>
        private static int StatementEnd(string code, int position)
        {
            var depth = 0;
            for (var i = position; i < code.Length; i++)
            {
                if (code[i] is '(' or '[' or '{') depth++;
                else if (code[i] is ')' or ']' or '}')
                {
                    if (depth == 0) return i;
                    depth--;
                }
                else if (code[i] == ';' && depth == 0) return i;
            }
            return -1;
        }

        /// <summary>
        /// Blanks comments and literal text in place (same length, newlines kept), keeping interpolation holes as
        /// code, and returns each regular or verbatim string literal's span and value.
        /// </summary>
        private static (string Code, List<Literal> Literals) Lex(string text)
        {
            var code = text.ToCharArray();
            var literals = new List<Literal>();
            var i = 0;
            LexCode(text, code, literals, ref i, inHole: false);
            return (new string(code), literals);
        }

        private static void LexCode(string t, char[] code, List<Literal> literals, ref int i, bool inHole)
        {
            var depth = 0;
            while (i < t.Length)
            {
                var c = t[i];
                var next = i + 1 < t.Length ? t[i + 1] : '\0';
                if (inHole)
                {
                    if (c == '{') depth++;
                    else if (c == '}' && depth-- == 0) return;
                }
                if (c == '/' && next == '/')
                {
                    while (i < t.Length && t[i] != '\n') code[i++] = ' ';
                }
                else if (c == '/' && next == '*')
                {
                    var end = t.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    end = end < 0 ? t.Length : end + 2;
                    for (; i < end; i++) if (t[i] != '\n') code[i] = ' ';
                }
                else if (c == '\'')
                {
                    code[i++] = ' ';
                    while (i < t.Length && t[i] != '\'' && t[i] != '\n')
                    {
                        if (t[i] == '\\' && i + 1 < t.Length) code[i++] = ' ';
                        code[i++] = ' ';
                    }
                    if (i < t.Length && t[i] == '\'') code[i++] = ' ';
                }
                else if (c == '"' || (c is '@' or '$' && (next == '"' || (next is '@' or '$' && i + 2 < t.Length && t[i + 2] == '"'))))
                {
                    LexString(t, code, literals, ref i);
                }
                else
                {
                    i++;
                }
            }
        }

        private static void LexString(string t, char[] code, List<Literal> literals, ref int i)
        {
            var start = i;
            var verbatim = false;
            var interpolated = false;
            while (t[i] != '"')
            {
                verbatim |= t[i] == '@';
                interpolated |= t[i] == '$';
                code[i++] = ' ';
            }
            code[i++] = ' ';
            var value = new StringBuilder();
            while (i < t.Length)
            {
                var c = t[i];
                if (!verbatim && c == '\\' && i + 1 < t.Length)
                {
                    value.Append(t[i + 1] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', var e => e });
                    code[i++] = ' ';
                    code[i++] = ' ';
                }
                else if (verbatim && c == '"' && i + 1 < t.Length && t[i + 1] == '"')
                {
                    value.Append('"');
                    code[i++] = ' ';
                    code[i++] = ' ';
                }
                else if (c == '"')
                {
                    code[i++] = ' ';
                    if (!interpolated) literals.Add(new Literal(start, i, value.ToString()));
                    return;
                }
                else if (!verbatim && c == '\n')
                {
                    return;
                }
                else if (interpolated && (c == '{' || c == '}') && i + 1 < t.Length && t[i + 1] == c)
                {
                    code[i++] = ' ';
                    code[i++] = ' ';
                }
                else if (interpolated && c == '{')
                {
                    code[i++] = ' ';
                    LexCode(t, code, literals, ref i, inHole: true);
                    if (i < t.Length) code[i++] = ' ';
                }
                else
                {
                    value.Append(c);
                    if (c != '\n') code[i] = ' ';
                    i++;
                }
            }
        }

        private static string McpSourceRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Temno.Mcp")))
                dir = dir.Parent;
            Assert.NotNull(dir);
            return Path.Combine(dir!.FullName, "src", "Temno.Mcp");
        }
    }

    [GeneratedRegex(@"(?m)^[ \t]*(?:(?:public|private|internal|protected|static|async|override|virtual|sealed|new|unsafe|partial|extern)\s+)+(?:[^;{}=()]|\([^;{}=()]*\))+?\s+(?<name>[A-Za-z_]\w*)\s*(?:<[^;{}()]*>)?\s*\(")]
    private static partial Regex MethodDeclaration();

    [GeneratedRegex(@"(?m)^[ \t]*(?:(?:public|private|internal|protected|static|readonly|const)\s+)+(?:[^;{}=()]|\([^;{}=()]*\))+?\s+(?<name>[A-Za-z_]\w*)\s*=(?![=>])")]
    private static partial Regex FieldDeclaration();

    [GeneratedRegex(@"\b(?:class|record|struct)\s+(?<name>[A-Za-z_]\w*)")]
    private static partial Regex ClassDeclaration();

    [GeneratedRegex(@"(?<![\w@])[A-Za-z_]\w*")]
    private static partial Regex Identifier();
}
