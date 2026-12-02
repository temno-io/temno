using Temno.Core.Generation;

namespace Temno.Generation;

public enum GenerationCreditEstimatePhase
{
    Loading,
    Unavailable,
    ProviderBilling,
    Idle,
    Estimating,
    Quoted,
    Submitting,
}

/// <summary>
/// Presentation state for the generation composer's credit estimate indicator.
/// Pure logic so both the inline spinner and status copy stay deterministic and unit-tested.
/// </summary>
public sealed record GenerationCreditEstimate(
    GenerationCreditEstimatePhase Phase,
    bool ShowSpinner,
    string Label,
    bool IsError,
    bool IsSubtle,
    bool IsInteractive,
    string AutomationName,
    string ToolTip)
{
    public static GenerationCreditEstimate Resolve(
        bool loading,
        bool busy,
        bool hasModel,
        bool hasHostedQuote,
        bool quoting,
        bool pendingQuote,
        int? quotedCredits,
        bool canCheckPrice,
        bool canCover,
        long? availableCredits = null)
    {
        var cancelCopy = HostedJobPhases.CancelCopy;

        if (loading)
        {
            return new(
                GenerationCreditEstimatePhase.Loading,
                ShowSpinner: false,
                Label: "—",
                IsError: false,
                IsSubtle: true,
                IsInteractive: false,
                AutomationName: "Loading generation models",
                ToolTip: "Loading available models");
        }

        if (busy)
        {
            var label = quotedCredits is { } cost ? FormatCredits(cost) : "Submitting";
            var name = quotedCredits is { } c
                ? $"Submitting generation for {FormatCredits(c)}"
                : "Submitting generation";
            return new(
                GenerationCreditEstimatePhase.Submitting,
                ShowSpinner: true,
                Label: label,
                IsError: false,
                IsSubtle: false,
                IsInteractive: false,
                AutomationName: name,
                ToolTip: "Submitting generation…");
        }

        if (hasHostedQuote && (quoting || pendingQuote))
        {
            return new(
                GenerationCreditEstimatePhase.Estimating,
                ShowSpinner: true,
                Label: "credits",
                IsError: false,
                IsSubtle: false,
                IsInteractive: !quoting && canCheckPrice,
                AutomationName: "Estimating generation credits",
                ToolTip: quoting
                    ? $"Estimating generation cost… {cancelCopy}"
                    : $"Estimating generation cost… Click to check now. {cancelCopy}");
        }

        if (!hasModel)
        {
            return new(
                GenerationCreditEstimatePhase.Unavailable,
                ShowSpinner: false,
                Label: "—",
                IsError: false,
                IsSubtle: true,
                IsInteractive: false,
                AutomationName: "No generation model selected",
                ToolTip: "Choose a generation model");
        }

        if (!hasHostedQuote)
        {
            return new(
                GenerationCreditEstimatePhase.ProviderBilling,
                ShowSpinner: false,
                Label: "Provider billing",
                IsError: false,
                IsSubtle: true,
                IsInteractive: false,
                AutomationName: "Provider billing",
                ToolTip: "Uses your configured provider billing");
        }

        if (quotedCredits is { } price)
        {
            var label = FormatCredits(price);
            var insufficient = !canCover;
            var toolTip = insufficient && availableCredits is { } avail
                ? $"Needs {label}; {avail} available. Click to check generation price. {cancelCopy}"
                : $"Check generation price. {cancelCopy}";
            return new(
                GenerationCreditEstimatePhase.Quoted,
                ShowSpinner: false,
                Label: label,
                IsError: insufficient,
                IsSubtle: false,
                IsInteractive: canCheckPrice,
                AutomationName: insufficient
                    ? $"{label}, insufficient balance"
                    : $"{label}, check generation price",
                ToolTip: toolTip);
        }

        return new(
            GenerationCreditEstimatePhase.Idle,
            ShowSpinner: false,
            Label: "— credits",
            IsError: false,
            IsSubtle: true,
            IsInteractive: canCheckPrice,
            AutomationName: "Check generation price",
            ToolTip: $"Check generation price. {cancelCopy}");
    }

    private static string FormatCredits(int credits) => credits == 1 ? "1 credit" : $"{credits} credits";
}
