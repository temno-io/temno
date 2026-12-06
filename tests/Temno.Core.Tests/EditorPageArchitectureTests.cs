using System.Text.RegularExpressions;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// WP-472 architectural guardrails for the decomposed editor shell and extracted panel controls.
/// Keeps <c>Views/Editor/</c> a thin coordinator, caps <c>EditorPage</c> field sprawl, forbids
/// sideways sibling-panel references across extracted control folders, preserves the drag-key
/// contract, enforces <c>IsTabStop="False"</c> on extracted <c>UserControl</c> hosts, and locks
/// the WP-253 flush-before-Undo/Redo command path.
/// </summary>
public sealed class EditorPageArchitectureTests
{
    private const int MaxEditorPageXamlLines = 350;
    private const int MaxViewsEditorTotalLines = 1400;
    private const int MaxEditorPageInstanceFields = 30;

    private static readonly string[] ExpectedViewsEditorFiles =
    [
        "EditorPage.Commands.cs",
        "EditorPage.Layout.cs",
        "EditorPage.xaml",
        "EditorPage.xaml.cs",
        "IEditorPanelSurface.cs",
    ];

    private static readonly string[] RightHandPanelControls =
    [
        "InspectorControl",
        "PreviewHostControl",
        "TimelineControl",
        "AgentPanelControl",
    ];

    private static readonly Dictionary<string, string[]> FolderTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MediaPanel"] = ["Temno.App.Controls.MediaPanel", "MediaRailControl", "MediaLibraryControl", "CaptionsTabControl", "AudioTabControl"],
        ["Timeline"] = ["Temno.App.Controls.TimelineChrome", "TimelineHeaderBarControl", "AudioLevelMeterControl"],
        ["Editor"] = ["Temno.App.Controls.Editor", "EditorTitleBarControl", "EditorShellLayoutController", "EditorKeyboardHelper", "EditorSessionTimers", "EditorTimelineOperations", "EditorAgentBannerResolver"],
        ["Export"] = ["Temno.App.Controls.Export", "ExportDialog", "ExportCoordinator"],
        ["Dialogs"] = ["Temno.App.Controls.Dialogs", "EditorDialogs"],
    };

    private static readonly Dictionary<string, string[]> MediaPanelLeafSiblings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MediaLibraryControl"] = ["CaptionsTabControl", "AudioTabControl", "TranscriptIndexControl"],
        ["CaptionsTabControl"] = ["MediaLibraryControl", "AudioTabControl", "TranscriptIndexControl"],
        ["AudioTabControl"] = ["MediaLibraryControl", "CaptionsTabControl", "TranscriptIndexControl"],
    };

    [Fact]
    public void EditorPageXaml_StaysWithinLineBudget()
    {
        var xamlPath = Path.Combine(AppSourceRoot(), "Views", "Editor", "EditorPage.xaml");
        var lines = File.ReadAllLines(xamlPath).Length;
        Assert.True(
            lines <= MaxEditorPageXamlLines,
            $"EditorPage.xaml has {lines} lines (budget <= {MaxEditorPageXamlLines}). Keep panel UI in extracted controls.");
    }

    [Fact]
    public void ViewsEditorFolder_StaysWithinLineBudgetAndExpectedFiles()
    {
        var dir = Path.Combine(AppSourceRoot(), "Views", "Editor");
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(ExpectedViewsEditorFiles, files);

        var totalLines = files.Sum(rel => File.ReadAllLines(Path.Combine(dir, rel)).Length);
        Assert.True(
            totalLines <= MaxViewsEditorTotalLines,
            $"src/Temno.App/Views/Editor/ totals {totalLines} lines (budget <= {MaxViewsEditorTotalLines}).");
    }

    [Fact]
    public void EditorPageCodeBehind_StaysWithinInstanceFieldBudget()
    {
        var dir = Path.Combine(AppSourceRoot(), "Views", "Editor");
        var fieldDecl = new Regex(
            @"^\s{4}(?:private|internal|protected|public)\s+(?!const\b|static\b|event\b|delegate\b|class\b|record\b|struct\b|enum\b|interface\b|sealed\b|abstract\b|partial\b|override\b|async\b)(?:readonly\s+)?[A-Za-z0-9_<>,\.\?\s\[\]]+\s+_[A-Za-z0-9_]+\s*(?:=|;)",
            RegexOptions.Multiline);

        var fields = new List<string>();
        foreach (var path in Directory.GetFiles(dir, "EditorPage*.cs"))
        {
            var code = StripComments(File.ReadAllText(path), isXaml: false);
            foreach (Match m in fieldDecl.Matches(code))
                fields.Add($"{Path.GetFileName(path)}: {m.Value.Trim()}");
        }

        Assert.True(
            fields.Count <= MaxEditorPageInstanceFields,
            $"EditorPage declares {fields.Count} instance fields (budget <= {MaxEditorPageInstanceFields}):\n"
            + string.Join('\n', fields));
    }

    [Fact]
    public void ExtractedPanelControls_NeverReferenceEditorPageOrSiblingPanels()
    {
        var controlsRoot = Path.Combine(AppSourceRoot(), "Controls");
        var violations = new List<string>();

        foreach (var (folder, _) in FolderTokens)
        {
            var folderPath = Path.Combine(controlsRoot, folder);
            Assert.True(Directory.Exists(folderPath), $"Missing extracted folder: Controls/{folder}");

            var forbidden = new List<string> { "EditorPage" };
            forbidden.AddRange(RightHandPanelControls);
            foreach (var (otherFolder, tokens) in FolderTokens)
            {
                if (!string.Equals(otherFolder, folder, StringComparison.OrdinalIgnoreCase))
                    forbidden.AddRange(tokens);
            }

            foreach (var file in Directory.GetFiles(folderPath, "*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is not ".cs" and not ".xaml") continue;

                var stripped = StripComments(File.ReadAllText(file), isXaml: ext == ".xaml");
                var rel = Path.GetRelativePath(AppSourceRoot(), file).Replace('\\', '/');

                foreach (var token in forbidden)
                {
                    if (ContainsIdentifier(stripped, token))
                        violations.Add($"{rel} references forbidden sibling/shell symbol '{token}'");
                }

                if (string.Equals(folder, "MediaPanel", StringComparison.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(file);
                    foreach (var (leafPrefix, leafForbidden) in MediaPanelLeafSiblings)
                    {
                        if (!name.StartsWith(leafPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var token in leafForbidden)
                        {
                            if (ContainsIdentifier(stripped, token))
                                violations.Add($"{rel} references sibling MediaPanel control '{token}'");
                        }
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Sideways panel/shell references found in extracted controls:\n" + string.Join('\n', violations));
    }

    [Fact]
    public void MediaDragKey_MatchesTimelineControlContract()
    {
        var mediaPath = Path.Combine(AppSourceRoot(), "Controls", "MediaPanel", "MediaLibraryControl.xaml.cs");
        var timelinePath = Path.Combine(AppSourceRoot(), "Controls", "TimelineControl.xaml.cs");
        var keyPattern = new Regex(@"const\s+string\s+MediaRefDragKey\s*=\s*""([^""]+)""");

        var mediaMatch = keyPattern.Match(File.ReadAllText(mediaPath));
        var timelineMatch = keyPattern.Match(File.ReadAllText(timelinePath));

        Assert.True(mediaMatch.Success, "MediaLibraryControl.MediaRefDragKey constant not found.");
        Assert.True(timelineMatch.Success, "TimelineControl.MediaRefDragKey constant not found.");
        Assert.Equal(timelineMatch.Groups[1].Value, mediaMatch.Groups[1].Value);
    }

    [Fact]
    public void EditorCommandRouter_FlushesPendingEditsBeforeUndoRedo()
    {
        var commandsPath = Path.Combine(AppSourceRoot(), "Views", "Editor", "EditorPage.Commands.cs");
        var source = File.ReadAllText(commandsPath);

        Assert.Contains("case EditorCommand.Undo: RunHistoryCommand(undo: true);", source);
        Assert.Contains("case EditorCommand.Redo: RunHistoryCommand(undo: false);", source);

        var runHistory = ExtractMethodBody(source, "private void RunHistoryCommand(bool undo)");
        var flushIdx = runHistory.IndexOf("FlushAllPendingEdits();", StringComparison.Ordinal);
        var undoIdx = runHistory.IndexOf("session.Undo();", StringComparison.Ordinal);
        var redoIdx = runHistory.IndexOf("session.Redo();", StringComparison.Ordinal);
        Assert.True(flushIdx >= 0, "RunHistoryCommand must call FlushAllPendingEdits().");
        Assert.True(undoIdx > flushIdx && redoIdx > flushIdx, "FlushAllPendingEdits() must execute before session.Undo()/Redo().");

        var flushBody = ExtractMethodBody(source, "private void FlushAllPendingEdits()");
        Assert.Contains("Inspector.EndPendingEdit()", flushBody);
        Assert.Contains("Preview.EndPendingTransformDrag", flushBody);
        Assert.Contains("surface.FlushPendingEdits()", flushBody);
    }

    [Fact]
    public void ExtractedUserControls_SetIsTabStopFalse()
    {
        var controlsRoot = Path.Combine(AppSourceRoot(), "Controls");
        var violations = new List<string>();

        foreach (var folder in FolderTokens.Keys)
        {
            var folderPath = Path.Combine(controlsRoot, folder);
            foreach (var xaml in Directory.GetFiles(folderPath, "*.xaml", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(xaml);
                var m = Regex.Match(text, @"<UserControl\b([^>]*)>", RegexOptions.Singleline);
                if (m.Success && !m.Groups[1].Value.Contains(@"IsTabStop=""False""", StringComparison.Ordinal))
                    violations.Add($"{Path.GetRelativePath(AppSourceRoot(), xaml).Replace('\\', '/')}: <UserControl> missing IsTabStop=\"False\"");
            }
        }

        string[] hostFiles =
        [
            Path.Combine(AppSourceRoot(), "Views", "Editor", "EditorPage.xaml"),
            Path.Combine(AppSourceRoot(), "Controls", "MediaPanel", "MediaRailControl.xaml"),
        ];
        string[] extractedPrefixes = ["editor:", "media:", "timeline:"];

        foreach (var host in hostFiles)
        {
            var text = File.ReadAllText(host);
            foreach (Match m in Regex.Matches(text, @"<([a-z]+:[A-Za-z0-9_]+)\b([^>]*)/?>", RegexOptions.Singleline))
            {
                var tag = m.Groups[1].Value;
                if (!extractedPrefixes.Any(p => tag.StartsWith(p, StringComparison.Ordinal))) continue;
                if (!m.Groups[2].Value.Contains(@"IsTabStop=""False""", StringComparison.Ordinal))
                    violations.Add($"{Path.GetRelativePath(AppSourceRoot(), host).Replace('\\', '/')}: hosted <{tag}> missing IsTabStop=\"False\"");
            }
        }

        Assert.True(violations.Count == 0, string.Join('\n', violations));
    }

    private static string AppSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Temno.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "Temno.App");
    }

    private static string StripComments(string text, bool isXaml)
    {
        if (isXaml)
            return Regex.Replace(text, @"<!--.*?-->", "", RegexOptions.Singleline);

        var withoutBlock = Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline);
        return Regex.Replace(withoutBlock, @"//[^\r\n]*", "");
    }

    private static bool ContainsIdentifier(string text, string symbol)
        => Regex.IsMatch(text, $@"(?<![A-Za-z0-9_]){Regex.Escape(symbol)}(?![A-Za-z0-9_])");

    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method signature not found: {signature}");
        var open = source.IndexOf('{', start);
        Assert.True(open > 0);
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0)
                return source[open..(i + 1)];
        }
        throw new InvalidOperationException($"Unbalanced braces for {signature}");
    }
}
