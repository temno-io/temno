using System.Text.Json;
using Temno.Core.IO;
using Temno.Environments;

namespace Temno.Core.Account;

/// <summary>
/// Tracks whether the optional one-time, unchecked email-updates prompt after first sign-in has already been
/// offered for a given Supabase project and account ID (WP-326). Stores only account IDs, never emails or tokens.
/// </summary>
public interface IEmailUpdatesPromptStore
{
    bool WasOffered(string? projectUrl, string? userId);
    void MarkOffered(string? projectUrl, string? userId);
}

public static class EmailUpdatesPromptRules
{
    /// <summary>
    /// True only after a fresh interactive sign-in when the user is not yet subscribed or suppressed, the list is
    /// open, and the prompt has never been offered for this account in this backend project.
    /// </summary>
    public static bool ShouldOfferAfterSignIn(
        AccountEmailUpdatesState? state,
        string? projectUrl,
        string? userId,
        IEmailUpdatesPromptStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (state is not { Status: AccountEmailUpdatesStatus.Unsubscribed, Available: true })
            return false;
        if (string.IsNullOrWhiteSpace(userId) || AccountStoreKey.Origin(projectUrl) is null)
            return false;
        return !store.WasOffered(projectUrl, userId);
    }

    /// <summary>
    /// True when the account already has a definitive status (pending, confirmed or suppressed), so the one-time
    /// first-sign-in prompt should be retired without ever showing it.
    /// </summary>
    public static bool ShouldRetireWithoutShowing(AccountEmailUpdatesState? state) =>
        state is { Status: AccountEmailUpdatesStatus.Pending or AccountEmailUpdatesStatus.Confirmed or AccountEmailUpdatesStatus.Suppressed };
}

public sealed class FileEmailUpdatesPromptStore : IEmailUpdatesPromptStore
{
    public const string FileName = "email-updates-prompt.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _rootDirectory;

    public FileEmailUpdatesPromptStore(string? rootDirectory = null)
    {
        _rootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? UserDataRoots.LocalAppDataRoot
            : rootDirectory;
    }

    public bool WasOffered(string? projectUrl, string? userId)
    {
        var normalizedUser = NormalizeUserId(userId);
        var path = PathFor(projectUrl);
        if (normalizedUser is null || path is null)
            return false;
        return LoadIds(path).Contains(normalizedUser);
    }

    public void MarkOffered(string? projectUrl, string? userId)
    {
        var normalizedUser = NormalizeUserId(userId);
        var path = PathFor(projectUrl);
        if (normalizedUser is null || path is null)
            return;

        var ids = LoadIds(path);
        if (!ids.Add(normalizedUser))
            return;

        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var payload = JsonSerializer.Serialize(
                new PromptState { OfferedUserIds = ids.OrderBy(x => x, StringComparer.Ordinal).ToList() },
                JsonOptions);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, payload);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort persistence; never breaks sign-in.
        }
    }

    internal string? PathFor(string? projectUrl) =>
        AccountStoreKey.Origin(projectUrl) is { } origin
            ? Path.Combine(_rootDirectory, "account", AccountStoreKey.Key(origin), FileName)
            : null;

    private static HashSet<string> LoadIds(string path)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(path))
                return set;
            var loaded = JsonSerializer.Deserialize<PromptState>(File.ReadAllText(path), JsonOptions);
            if (loaded?.OfferedUserIds is null)
                return set;
            foreach (var id in loaded.OfferedUserIds)
            {
                if (NormalizeUserId(id) is { } normalized)
                    set.Add(normalized);
            }
        }
        catch
        {
            // Corrupt file falls back to empty set.
        }

        return set;
    }

    private static string? NormalizeUserId(string? userId) =>
        string.IsNullOrWhiteSpace(userId) ? null : userId.Trim().ToLowerInvariant();

    private sealed class PromptState
    {
        public List<string> OfferedUserIds { get; set; } = [];
    }
}
