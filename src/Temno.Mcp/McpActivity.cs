namespace Temno.Mcp;

/// <summary>One authorized request an external client made (WP-460).</summary>
/// <param name="At">When the server finished it.</param>
/// <param name="Method">The JSON-RPC method, for example <c>tools/call</c>.</param>
/// <param name="Tool">The tool a <c>tools/call</c> named, otherwise null.</param>
/// <param name="Client">The <c>clientInfo.name</c> the client sent at <c>initialize</c>, when known.</param>
/// <param name="Outcome"><c>ok</c>, <c>error</c>, <c>refused</c> (the access mode or the user said no) or <c>declined</c>.</param>
public sealed record McpRequestRecord(DateTimeOffset At, string Method, string? Tool, string? Client, string Outcome);

/// <summary>
/// WP-460: the health readout in Settings → MCP. Process-wide, so it survives the listener being rebuilt when the
/// switch or the token changes. Holds the last request only; nothing here is written to disk.
/// </summary>
public static class McpActivity
{
    private static readonly object Gate = new();
    private static McpRequestRecord? _last;
    private static long _count;
    private static string? _lastClient;

    /// <summary>Raised after each recorded request, on the request's thread. Handlers must not block.</summary>
    public static event EventHandler? Changed;

    public static McpRequestRecord? Last
    {
        get { lock (Gate) return _last; }
    }

    /// <summary>Authorized requests since the app started.</summary>
    public static long Count
    {
        get { lock (Gate) return _count; }
    }

    /// <summary>The client name from the most recent <c>initialize</c>, when it sent one.</summary>
    public static string? LastClient
    {
        get { lock (Gate) return _lastClient; }
    }

    public static void RecordClient(string? clientName)
    {
        if (string.IsNullOrWhiteSpace(clientName))
            return;
        lock (Gate)
            _lastClient = clientName.Trim().Length > 80 ? clientName.Trim()[..80] : clientName.Trim();
    }

    public static void Record(string method, string? tool, string outcome)
    {
        lock (Gate)
        {
            _last = new McpRequestRecord(DateTimeOffset.Now, method, tool, _lastClient, outcome);
            _count++;
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>For tests.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _last = null;
            _count = 0;
            _lastClient = null;
        }
    }
}
