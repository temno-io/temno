using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Temno.Core.IO;

namespace Temno.Mcp;

/// <summary>
/// User-local MCP service prefs. Path: <c>mcp-preferences.json</c> under the build's local data root
/// (<c>%LocalAppData%\Temno</c>, or <c>Temno-Dev</c> for a development build).
/// Mac: UserDefaults <c>io.palmier.pro.mcp.enabled</c> (default on). Windows also persists the POST token
/// so client configs (Claude, Codex, Antigravity, Grok Build, Custom) survive app restarts, the external
/// agent access mode (WP-460) and the client last picked in Settings → MCP.
/// </summary>
public sealed class McpPreferences
{
    public bool Enabled { get; set; } = true;
    public string AuthToken { get; set; } = "";

    /// <summary>WP-460: what connected agents may do. Read on every call, so a change applies at once.</summary>
    public McpExternalAccess ExternalAccess { get; set; } = McpExternalAccess.Ask;

    /// <summary>The setup snippet last picked in Settings → MCP, or null for the default.</summary>
    public string? SelectedClient { get; set; }

    public static string DefaultPath =>
        Path.Combine(
            UserDataRoots.LocalAppDataRoot,
            "mcp-preferences.json");

    public static string NewAuthToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static McpPreferences Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FileDto? dto = null;
        try
        {
            if (File.Exists(path))
                dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            dto = null;
        }

        var prefs = new McpPreferences
        {
            Enabled = dto?.Enabled ?? true,
            AuthToken = dto?.AuthToken?.Trim() ?? "",
            ExternalAccess = McpExternalAccessPolicy.FromWire(dto?.ExternalAccess),
            SelectedClient = McpClientSetup.NormalizeClientId(dto?.SelectedClient),
        };
        if (!LooksLikeToken(prefs.AuthToken))
            prefs.AuthToken = NewAuthToken();
        return prefs;
    }

    public static McpPreferences LoadOrCreate(string? path = null)
    {
        var file = path ?? DefaultPath;
        var previousToken = TryReadToken(file);
        var prefs = Load(file);
        if (previousToken is null || !string.Equals(previousToken, prefs.AuthToken, StringComparison.Ordinal))
            Save(prefs, file);
        return prefs;
    }

    public static void Save(McpPreferences prefs, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        if (!LooksLikeToken(prefs.AuthToken))
            prefs.AuthToken = NewAuthToken();

        var file = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(
            new FileDto
            {
                Enabled = prefs.Enabled,
                AuthToken = prefs.AuthToken,
                ExternalAccess = McpExternalAccessPolicy.ToWire(prefs.ExternalAccess),
                SelectedClient = McpClientSetup.NormalizeClientId(prefs.SelectedClient),
            },
            JsonOptions);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, file, overwrite: true);
    }

    public static bool LooksLikeToken(string? token)
        => !string.IsNullOrWhiteSpace(token)
           && token.Length >= 32
           && token.All(Uri.IsHexDigit);

    private static string? TryReadToken(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path), JsonOptions);
            var token = dto?.AuthToken?.Trim();
            return LooksLikeToken(token) ? token : null;
        }
        catch
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private sealed class FileDto
    {
        [JsonPropertyName("enabled")]
        public bool? Enabled { get; set; }

        [JsonPropertyName("authToken")]
        public string? AuthToken { get; set; }

        [JsonPropertyName("externalAccess")]
        public string? ExternalAccess { get; set; }

        [JsonPropertyName("selectedClient")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SelectedClient { get; set; }
    }

    /// <summary>
    /// WP-460: the access mode as saved now, read without minting or saving a token. Missing or unreadable reads as
    /// <see cref="McpExternalAccess.Ask"/>.
    /// </summary>
    public static McpExternalAccess ReadExternalAccess(string? path = null)
    {
        try
        {
            var file = path ?? DefaultPath;
            if (!File.Exists(file))
                return McpExternalAccess.Ask;
            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(file), JsonOptions);
            return McpExternalAccessPolicy.FromWire(dto?.ExternalAccess);
        }
        catch
        {
            return McpExternalAccess.Ask;
        }
    }
}
