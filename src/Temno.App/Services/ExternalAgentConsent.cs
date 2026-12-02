using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Theme;
using Temno.Core.Agent;

namespace Temno.App.Services;

/// <summary>
/// WP-460: asks the user in Temno about one call an agent connected over MCP made, when the external access mode is
/// Ask. The same prompt the Agent panel shows, saying who asked. The answer is an approval for exactly that request;
/// Don't allow, closing, a timeout or cancellation answer no. A prompt that cannot open throws, which the server
/// reports as a refusal.
/// </summary>
public sealed class ExternalAgentConsent : IAgentToolConsent
{
    // WinUI shows one ContentDialog at a time, so a second call waits for the first prompt to close.
    private readonly SemaphoreSlim _prompt = new(1, 1);

    public async Task<AgentToolApproval?> AskAsync(AgentToolConsentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _prompt.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<AgentToolApproval?> shown;
        try
        {
            shown = Start(request, cancellationToken);
        }
        catch
        {
            _prompt.Release();
            throw;
        }
        // The next prompt waits for this dialog to close, not only for this caller to stop waiting.
        _ = shown.ContinueWith(static (task, gate) =>
            {
                _ = task.Exception; // observed here when the caller stopped waiting first
                ((SemaphoreSlim)gate!).Release();
            }, _prompt, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await shown.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task<AgentToolApproval?> Start(AgentToolConsentRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var window = App.MainAppWindow ?? throw new InvalidOperationException("Temno has no open window to ask in");
        var queue = window.DispatcherQueue;
        if (queue.HasThreadAccess)
            return ShowAsync(window, request, cancellationToken);

        var answer = new TaskCompletionSource<AgentToolApproval?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(async () =>
            {
                try { answer.TrySetResult(await ShowAsync(window, request, cancellationToken).ConfigureAwait(true)); }
                catch (Exception ex) { answer.TrySetException(ex); }
            }))
            throw new InvalidOperationException("Temno's window is closing");
        return answer.Task;
    }

    private static async Task<AgentToolApproval?> ShowAsync(Window window, AgentToolConsentRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (window.Content is not FrameworkElement { XamlRoot: { } root })
            throw new InvalidOperationException("Temno has no open window to ask in");

        var dialog = AppDialog.Create(root);
        dialog.Title = request.Title;
        dialog.Content = AgentConsentContent.Build(request, AgentConsentContent.ExternalIntro);
        dialog.PrimaryButtonText = request.Action;
        dialog.CloseButtonText = "Don't allow";
        dialog.DefaultButton = ContentDialogButton.Close;
        var queue = window.DispatcherQueue;
        using var hide = cancellationToken.Register(() => queue.TryEnqueue(dialog.Hide));
        // A cancel that lands while the dialog is still opening would find nothing to hide.
        dialog.Opened += (_, _) =>
        {
            if (cancellationToken.IsCancellationRequested)
                dialog.Hide();
        };
        FlashIfInBackground(window);

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // WinUI refuses a second ContentDialog (Settings, Help → MCP Instructions, another prompt) with a COM error.
            throw new InvalidOperationException("another dialog is open in Temno", ex);
        }
        return result == ContentDialogResult.Primary && !cancellationToken.IsCancellationRequested
            ? new AgentToolApproval(request.Id) : null;
    }

    // The agent usually runs in a terminal or another app, so the prompt would otherwise wait unseen.
    private static void FlashIfInBackground(Window window)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero || GetForegroundWindow() == hwnd)
                return;
            var info = new FlashWindowInfo
            {
                Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
                Window = hwnd,
                Flags = FlashAll | FlashUntilForeground,
            };
            FlashWindowEx(ref info);
        }
        catch (Exception)
        {
            // Flashing is a courtesy; the prompt is already open in the window.
        }
    }

    private const uint FlashAll = 0x3;
    private const uint FlashUntilForeground = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashWindowInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}

/// <summary>The body of a consent prompt (WP-400, WP-460): who asked, then the exact file, folder, address, model or limit.</summary>
internal static class AgentConsentContent
{
    public const string InAppIntro = "The agent asked to do this. It runs only if you allow it, and only this once.";

    public const string ExternalIntro =
        "An agent connected over MCP asked to do this. It runs only if you allow it, and only this once.";

    public static StackPanel Build(AgentToolConsentRequest request, string intro)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = new StackPanel { Spacing = AppTheme.Spacing.Md, MaxWidth = AppTheme.GenerationPanel.PopoverWidth };
        body.Children.Add(new TextBlock
        {
            Text = intro,
            FontSize = AppTheme.FontSize.SmMd,
            Foreground = AppTheme.Text.SecondaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        foreach (var (label, value) in request.Details)
        {
            body.Children.Add(new StackPanel
            {
                Spacing = AppTheme.Spacing.Xxs,
                Children =
                {
                    new TextBlock { Text = label, FontSize = AppTheme.FontSize.Sm, Foreground = AppTheme.Text.TertiaryBrush },
                    new TextBlock
                    {
                        Text = value,
                        FontSize = AppTheme.FontSize.SmMd,
                        Foreground = AppTheme.Text.PrimaryBrush,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                    },
                },
            });
        }
        if (request.Note is { Length: > 0 } note)
            body.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = AppTheme.FontSize.Sm,
                Foreground = AppTheme.Text.TertiaryBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
        return body;
    }
}
