using Temno.Core.Agent.Skills;

namespace Temno.Core.Agent;

public interface IToolRunner
{
    Task<AgentToolExecutionResult> ExecuteAsync(
        string name,
        string inputJson,
        CancellationToken cancellationToken);
}

public readonly record struct AgentToolExecutionResult(
    IReadOnlyList<AgentToolResultBlock> Content,
    bool IsError)
{
    public static AgentToolExecutionResult Ok(string text) =>
        new([AgentToolResultBlock.FromText(text)], false);

    public static AgentToolExecutionResult Error(string message) =>
        new([AgentToolResultBlock.FromText(message)], true);
}

/// <summary>
/// A chat endpoint on the user's own key. <see cref="AnthropicClient"/> speaks Anthropic Messages and
/// <see cref="OpenAiCompatibleAgentClient"/> OpenAI-compatible Chat Completions (OpenAI, OpenRouter, local servers).
/// Both stream, and both return the reply as Temno's blocks.
/// </summary>
public interface IAgentChatClient
{
    /// <summary>True when the client has what it needs to send (a key, or a local server that takes none).</summary>
    bool HasApiKey { get; }

    Task<AnthropicTurn> CompleteAsync(AgentChatRequest request, CancellationToken cancellationToken = default);
}

/// <summary>One model call on the user's own key.</summary>
public sealed class AgentChatRequest
{
    public required string System { get; init; }
    public required IReadOnlyList<AnthropicToolSchema> Tools { get; init; }
    public required IReadOnlyList<AgentMessage> Messages { get; init; }

    /// <summary>The closing report: tools stay defined for the history, but none may be called.</summary>
    public bool ToolsOff { get; init; }

    /// <summary>Temno's instruction after the history, as the user's last words. Never saved in the chat.</summary>
    public string? FinalInstruction { get; init; }

    /// <summary>Each fragment of visible reply text as it streams.</summary>
    public Action<string>? OnTextDelta { get; init; }
}

/// <summary>
/// Which images a request on the user's own key carries, desktop budget: the newest
/// <see cref="HostedImages.HistoryImages"/> within <see cref="HostedImages.HistoryImageChars"/>, a tool result's first
/// frames before its later ones. The message being sent always carries its own attachments. Each image left out is named
/// in a note where it was.
/// </summary>
public sealed class AgentImageBudget
{
    private readonly HashSet<object> _kept = new(ReferenceEqualityComparer.Instance);

    /// <summary>For a model that takes no images: every image becomes a note saying so.</summary>
    public static AgentImageBudget NoImages { get; } = new() { TextOnly = true };

    public bool TextOnly { get; private init; }

    public static AgentImageBudget For(IReadOnlyList<AgentMessage> messages)
    {
        var budget = new AgentImageBudget();
        int count = 0;
        long room = HostedImages.HistoryImageChars;
        var last = messages.Count - 1;
        while (last >= 0 && messages[last].Role == AgentMessageRole.system) last--;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (message.Role == AgentMessageRole.system) continue;
            var sending = i == last && message.Role == AgentMessageRole.user;
            foreach (var image in message.Images ?? [])
            {
                var cost = image.Base64?.Length ?? 0;
                if (string.IsNullOrEmpty(image.Base64)) continue;
                if (sending || (count < HostedImages.HistoryImages && cost <= room))
                {
                    budget._kept.Add(image);
                    count++;
                    room -= cost;
                }
            }
            foreach (var block in message.Blocks.Where(b => b.Kind == AgentContentBlock.KindToolResult))
                foreach (var item in (block.Content ?? []).Where(c => c.Kind == AgentToolResultBlock.KindImage && !string.IsNullOrEmpty(c.Base64)))
                {
                    var cost = item.Base64!.Length;
                    if (count < HostedImages.HistoryImages && cost <= room)
                    {
                        budget._kept.Add(item);
                        count++;
                        room -= cost;
                    }
                }
        }
        return budget;
    }

    public bool Keeps(AgentImageAttachment image) => _kept.Contains(image);
    public bool Keeps(AgentToolResultBlock image) => _kept.Contains(image);

    /// <summary>"[Temno: images 2–3 of 3 …]" for the positions left out, or null when none was.</summary>
    public static string? Note(IReadOnlyList<int> omitted, int total, string where) => omitted.Count == 0 ? null
        : $"[Temno: {HostedImages.Positions(omitted, total)} {where} {(omitted.Count == 1 ? "is" : "are")} no longer attached.]";

    /// <summary><see cref="Note"/>, or for a model that takes no images, a note that says so.</summary>
    public string? Omitted(IReadOnlyList<int> omitted, int total, string where) => !TextOnly ? Note(omitted, total, where)
        : omitted.Count == 0 ? null
        : $"[Temno: {HostedImages.Positions(omitted, total)} {where} {(omitted.Count == 1 ? "was" : "were")} not sent: this model does not take images.]";
}

public sealed class AgentConversation
{
    // Was 8, which cut long edits off mid-task; past the cap the model writes a closing report with tools off.
    public const int DefaultMaxIterations = 20;

    public static string StepLimitInstruction(int steps) =>
        $"[Temno] Stop working now: this chat reached its limit of {steps} steps for one message. Do not call tools or start "
        + "new edits. In a short reply to the user, state (1) what was changed or verified, counting only what tool results "
        + "confirm, (2) what remains unfinished, and (3) any decision the user needs to make. If a tool result is missing or "
        + "unclear, say that outcome is uncertain.";

    public AgentConversation(ChatSession? session = null)
    {
        Session = session ?? new ChatSession();
    }

    public ChatSession Session { get; }

    /// <param name="gate">
    /// Decides each model tool call. Without one, only the offered tools run and anything that needs the
    /// user's approval (an export, a file outside the project, a download, a paid generation) is refused.
    /// </param>
    /// <param name="images"> the user's attachments for this message.</param>
    /// <param name="onUpdate">
    /// Called after each change to <see cref="Session"/> (a streamed fragment, a reply, a tool result), outside
    /// the session lock. Every change is made under <see cref="ChatSession.SyncRoot"/>, so a reader may snapshot the
    /// session from another thread while the reply streams.
    /// </param>
    public async Task SendUserAsync(
        string text,
        IAgentChatClient client,
        IReadOnlyList<AnthropicToolSchema> tools,
        IToolRunner toolRunner,
        string? systemPrompt = null,
        int maxIterations = DefaultMaxIterations,
        CancellationToken cancellationToken = default,
        AgentToolGate? gate = null,
        IReadOnlyList<AgentImageAttachment>? images = null,
        Action? onUpdate = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(toolRunner);
        var offered = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        gate ??= new AgentToolGate(offered);

        if (!client.HasApiKey)
        {
            throw new AnthropicClientException(
                AnthropicClientErrorKind.MissingApiKey,
                AgentSetup.MissingKeyError);
        }

        var trimmed = text.Trim();
        var attached = images is { Count: > 0 } ? images : null;
        if (trimmed.Length == 0 && attached is null)
            return;
        if (attached is not null)
        {
            if (attached.Count > ChatImageLimits.MaxPerMessage)
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidRequest,
                    $"A message can carry up to {ChatImageLimits.MaxPerMessage} images.");
            if (attached.Any(i => !ChatImageLimits.IsValid(i)))
                throw new AnthropicClientException(AnthropicClientErrorKind.InvalidRequest,
                    "An attached image could not be read as a PNG or JPEG. Remove it and attach it again.");
        }

        Mutate(onUpdate, () =>
        {
            Session.Messages.Add(AgentMessage.User(trimmed, attached));
            TouchTitle(trimmed.Length > 0 ? trimmed : HostedAgentConversation.AttachmentTitle(attached!.Count));
        });

        // The skill index is read as each message is sent, and only offered with the tool that reads a skill.
        var system = string.IsNullOrWhiteSpace(systemPrompt)
            ? AgentInstructions.WithSkills(AgentInstructions.InApp,
                tools.Any(t => t.Name == SkillIndex.Tool) ? SkillLibrary.IndexSection() : null)
            : systemPrompt;
        var cap = Math.Max(1, maxIterations);

        try
        {
            for (var i = 0; i < cap; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var assistant = await CompleteAsync(client, system, tools, toolsOff: false, instruction: null, onUpdate,
                    cancellationToken).ConfigureAwait(false);

                var toolUses = assistant.Blocks
                    .Where(b => b.Kind == AgentContentBlock.KindToolUse)
                    .ToList();
                if (toolUses.Count == 0)
                    break;

                var results = new List<AgentContentBlock>();
                try
                {
                    foreach (var use in toolUses)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var name = use.Name ?? "";
                        var input = string.IsNullOrWhiteSpace(use.Input) ? "{}" : use.Input;
                        AgentToolExecutionResult executed;
                        try
                        {
                            // The execution point: an unoffered tool, or a call the user did not allow, never runs.
                            var admission = await gate.AdmitAsync(name, input, offered, cancellationToken)
                                .ConfigureAwait(false);
                            executed = admission.Allowed
                                ? await toolRunner.ExecuteAsync(admission.Name, admission.InputJson, cancellationToken)
                                    .ConfigureAwait(false)
                                : AgentToolExecutionResult.Error(admission.Refusal!);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            executed = AgentToolExecutionResult.Error(ex.Message);
                        }

                        results.Add(AgentContentBlock.ToolResult(
                            use.Id ?? "",
                            executed.Content,
                            executed.IsError));
                    }
                }
                catch (OperationCanceledException)
                {
                    if (results.Count > 0)
                        Mutate(onUpdate, () => Session.Messages.Add(new AgentMessage { Role = AgentMessageRole.user, Blocks = results }));
                    throw;
                }

                Mutate(onUpdate, () => Session.Messages.Add(new AgentMessage { Role = AgentMessageRole.user, Blocks = results }));

                // The last step ran tools. Rather than stop on a tool result, ask once more with tools off for a
                // report of what the results confirm; any tool call it returns anyway is dropped, never run.
                if (i == cap - 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await CompleteAsync(client, system, tools, toolsOff: true, StepLimitInstruction(cap), onUpdate,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Mutate(onUpdate, () => ResolveOrphanToolUses("Cancelled"));
            throw;
        }
        finally
        {
            Mutate(onUpdate, () =>
            {
                // The provider's raw reply is only for this message's tool loop.
                foreach (var message in Session.Messages) message.ProviderContent = null;
            });
        }
    }

    /// <summary>One call, streamed into the session: the reply's text appears as it arrives and is replaced by the final blocks.</summary>
    private async Task<AgentMessage> CompleteAsync(IAgentChatClient client, string system, IReadOnlyList<AnthropicToolSchema> tools,
        bool toolsOff, string? instruction, Action? onUpdate, CancellationToken cancellationToken)
    {
        List<AgentMessage> history;
        lock (Session.SyncRoot)
            history = [.. Session.Messages];
        AgentMessage? streaming = null;
        var request = new AgentChatRequest
        {
            System = system,
            Tools = tools,
            Messages = history,
            ToolsOff = toolsOff,
            FinalInstruction = instruction,
            OnTextDelta = part =>
            {
                if (part.Length == 0) return;
                Mutate(onUpdate, () =>
                {
                    if (streaming is null)
                    {
                        streaming = AgentMessage.Assistant(AgentContentBlock.FromText(""));
                        Session.Messages.Add(streaming);
                    }
                    streaming.Blocks[0].Text += part;
                });
            },
        };
        var turn = await client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        var blocks = toolsOff ? turn.Blocks.Where(b => b.Kind != AgentContentBlock.KindToolUse).ToList() : [.. turn.Blocks];
        AgentMessage assistant = null!;
        Mutate(onUpdate, () =>
        {
            if (streaming is not null)
            {
                streaming.Blocks = blocks;
                assistant = streaming;
            }
            else
            {
                assistant = AgentMessage.Assistant([.. blocks]);
                Session.Messages.Add(assistant);
            }
            // A report whose tool calls were dropped no longer matches the provider's reply, so it is rebuilt from blocks.
            assistant.ProviderContent = toolsOff ? null : turn.ProviderContent;
        });
        return assistant;
    }

    private void Mutate(Action? onUpdate, Action mutation)
    {
        lock (Session.SyncRoot)
        {
            mutation();
            Session.UpdatedAt = DateTimeOffset.UtcNow;
        }
        onUpdate?.Invoke();
    }

    internal static void ResolveOrphanToolUses(ChatSession session, string reason = "Cancelled")
    {
        ArgumentNullException.ThrowIfNull(session);
        for (var i = 0; i < session.Messages.Count; i++)
        {
            var message = session.Messages[i];
            if (message.Role != AgentMessageRole.assistant)
                continue;

            var toolUseIds = message.Blocks
                .Where(b => b.Kind == AgentContentBlock.KindToolUse)
                .Select(b => b.Id ?? "")
                .Where(id => id.Length > 0)
                .ToList();
            if (toolUseIds.Count == 0)
                continue;

            var next = NextNonSystemIndex(session, i);
            var nextIsToolResult = next < session.Messages.Count
                && session.Messages[next].Role == AgentMessageRole.user
                && session.Messages[next].Blocks.Exists(b => b.Kind == AgentContentBlock.KindToolResult);
            var resolved = nextIsToolResult
                ? session.Messages[next].Blocks
                    .Where(b => b.Kind == AgentContentBlock.KindToolResult)
                    .Select(b => b.ToolUseId ?? "")
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

            var orphans = toolUseIds.Where(id => !resolved.Contains(id)).ToList();
            if (orphans.Count == 0)
                continue;

            var synthetic = orphans
                .Select(id => AgentContentBlock.ToolResult(
                    id,
                    [AgentToolResultBlock.FromText(reason)],
                    isError: true))
                .ToList();
            if (nextIsToolResult)
                session.Messages[next].Blocks.InsertRange(0, synthetic);
            else
                session.Messages.Insert(next, new AgentMessage
                {
                    Role = AgentMessageRole.user,
                    Blocks = synthetic,
                });
        }
    }

    private void ResolveOrphanToolUses(string reason) =>
        ResolveOrphanToolUses(Session, reason);

    private static int NextNonSystemIndex(ChatSession session, int after)
    {
        var i = after + 1;
        while (i < session.Messages.Count && session.Messages[i].Role == AgentMessageRole.system)
            i++;
        return i;
    }

    private void TouchTitle(string userText)
    {
        if (Session.Title == "New chat")
        {
            var line = userText.ReplaceLineEndings(" ").Trim();
            Session.Title = line.Length <= 40 ? line : line[..40];
        }
    }
}
