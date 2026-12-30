using System.Text.RegularExpressions;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// The desktop app hands <c>DispatcherQueue.TryEnqueue</c> a lambda, never a method group on an object. CsWinRT
/// marshals a method group whose target is a WinRT object (a <c>ContentDialog</c>, say) as that object, and casting it
/// to <c>DispatcherQueueHandler</c> throws <see cref="InvalidCastException"/>. A consent prompt's cancel callback did
/// this from a timer thread and ended the app whenever a prompt timed out.
/// </summary>
public sealed class DispatcherHandlerSourceTests
{
    // Method groups whose target is not a WinRT object, so CsWinRT has nothing to unwrap.
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["ToolExecutor.WakeHostedWatcher"] = "a static method: the delegate has no target",
        ["_timers.ScheduleRefresh"] = "EditorSessionTimers is a plain C# class",
    };

    private static readonly Regex MemberMethodGroup = new(
        @"\bTryEnqueue\(\s*(?:[^(),]+,\s*)?(?<handler>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)+)\s*\)", RegexOptions.Compiled);

    [Fact]
    public void TryEnqueue_IsNeverGivenAMethodGroupOnAnObject()
    {
        var found = Scan().ToList();
        var offending = found.Where(hit => !Allowed.ContainsKey(hit.Handler)).Select(hit => hit.Where).ToList();
        Assert.True(offending.Count == 0,
            "Pass TryEnqueue a lambda, such as () => dialog.Hide(): CsWinRT marshals a method group on a WinRT object "
            + "as that object and throws InvalidCastException.\n" + string.Join("\n", offending));

        var stale = Allowed.Keys.Where(handler => found.All(hit => hit.Handler != handler)).ToList();
        Assert.True(stale.Count == 0, "No longer in the app, so remove from Allowed: " + string.Join(", ", stale));
    }

    [Theory]
    [InlineData("using var hide = cancellationToken.Register(() => queue.TryEnqueue(dialog.Hide));", "dialog.Hide")]
    [InlineData("using var hide = cancellationToken.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));", "dialog.Hide")]
    [InlineData("queue.TryEnqueue(DispatcherQueuePriority.Low, _owner.Refresh);", "_owner.Refresh")]
    public void TheScan_FindsTheShapeThatCrashed(string line, string handler)
        => Assert.Equal(handler, Assert.Single(MemberMethodGroup.Matches(line)).Groups["handler"].Value);

    [Theory]
    [InlineData("queue.TryEnqueue(() => dialog.Hide());")]
    [InlineData("DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => Refresh());")]
    [InlineData("DispatcherQueue.TryEnqueue(Refresh);")]
    public void TheScan_PassesLambdasAndOwnMethods(string line) => Assert.Empty(MemberMethodGroup.Matches(line));

    private static IEnumerable<(string Handler, string Where)> Scan()
    {
        var root = AppSourceRoot();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.StartsWith("bin/", StringComparison.Ordinal) || rel.StartsWith("obj/", StringComparison.Ordinal))
                continue;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var code = lines[i];
                var comment = code.IndexOf("//", StringComparison.Ordinal);
                if (comment >= 0)
                    code = code[..comment];
                foreach (Match match in MemberMethodGroup.Matches(code))
                    yield return (match.Groups["handler"].Value, $"{rel}:{i + 1}: {lines[i].Trim()}");
            }
        }
    }

    private static string AppSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Temno.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "Temno.App");
    }
}
