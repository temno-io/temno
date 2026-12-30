using System.Security.Cryptography;
using System.Text;
using Temno.Core.Account;
using Temno.Core.Agent;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Ui;
using Temno.Environments;
using Xunit;

namespace Temno.Core.Tests;

public sealed class EditorUiPoliciesTests
{
    [Fact]
    public void EffectParameterLabels_NamesEveryRegisteredEffectParameter()
    {
        foreach (var (effectId, descriptor) in EffectRegistry.Descriptors)
        {
            var displayName = EffectRegistry.GetDisplayName(effectId);
            foreach (var spec in descriptor.Params)
            {
                var label = EffectParameterLabels.Format(spec.Key);
                var sliderName = EffectParameterLabels.SliderAccessibleName(displayName, spec.Key);
                var fieldName = EffectParameterLabels.FieldAccessibleName(displayName, spec.Key);
                var tooltip = EffectParameterLabels.SliderTooltip(displayName, spec.Key, spec.Min, spec.Max);

                Assert.False(string.IsNullOrWhiteSpace(label));
                Assert.Contains(displayName, sliderName, StringComparison.Ordinal);
                Assert.Contains(label, sliderName, StringComparison.Ordinal);
                Assert.NotEqual(sliderName, fieldName);
                Assert.EndsWith(" value", fieldName, StringComparison.Ordinal);
                Assert.Contains(displayName, tooltip, StringComparison.Ordinal);
                Assert.Contains(label, tooltip, StringComparison.Ordinal);
            }
        }

        Assert.Equal("Key hue", EffectParameterLabels.Format("keyHue"));
        Assert.Equal("Lift X", EffectParameterLabels.Format("lift_x"));
        Assert.Equal("EV", EffectParameterLabels.Format("ev"));
        Assert.Equal("Custom gain", EffectParameterLabels.Format("customGain"));
    }

    [Fact]
    public void InspectorRetimingPolicy_HidesSpeedForNestedCarriersAndAdjustmentLayersWithoutMutatingSavedSpeed()
    {
        var nested = new Clip
        {
            Id = "nest-1",
            MediaType = ClipType.video,
            SourceClipType = ClipType.sequence,
            Speed = 1.75,
        };
        var adjustment = new Clip
        {
            Id = "adj-1",
            MediaType = ClipType.image,
            MediaRef = Clip.AdjustmentMediaRef,
            Speed = 1.0,
        };
        var normal = new Clip
        {
            Id = "vid-1",
            MediaType = ClipType.video,
            Speed = 1.25,
        };

        var byId = new Dictionary<string, Clip>
        {
            [nested.Id] = nested,
            [adjustment.Id] = adjustment,
            [normal.Id] = normal,
        };
        Clip? Lookup(string id) => byId.GetValueOrDefault(id);

        Assert.False(nested.SupportsRetiming);
        Assert.False(InspectorRetimingPolicy.CanShowSpeed([nested]));
        Assert.Empty(InspectorRetimingPolicy.ResolveSpeedTargets([nested.Id], Lookup));
        Assert.Equal(1.75, nested.Speed);

        Assert.False(adjustment.SupportsRetiming);
        Assert.False(InspectorRetimingPolicy.CanShowSpeed([adjustment]));
        Assert.Empty(InspectorRetimingPolicy.ResolveSpeedTargets([adjustment.Id], Lookup));

        Assert.True(InspectorRetimingPolicy.CanShowSpeed([normal]));
        Assert.Equal([normal.Id], InspectorRetimingPolicy.ResolveSpeedTargets([normal.Id], Lookup));

        // Mixed normal + nested carrier shows Speed for the retimable clip only and filters the nest out of writes.
        Assert.True(InspectorRetimingPolicy.CanShowSpeed([nested, normal]));
        Assert.Equal([normal], InspectorRetimingPolicy.FilterRetimable([nested, normal]));
        Assert.Equal([normal.Id], InspectorRetimingPolicy.ResolveSpeedTargets([nested.Id, normal.Id], Lookup));

        // Selection including an adjustment layer keeps Playback hidden.
        Assert.False(InspectorRetimingPolicy.CanShowSpeed([adjustment, normal]));
    }

    [Fact]
    public void LargeDraftPolicy_ThresholdsAndVerbatimComposition()
    {
        var shortText = "Trim the intro to 3 seconds and add captions.";
        Assert.False(LargeDraftPolicy.ShouldAttachAsChip(shortText));

        var fortyLines = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"Line {i}: sample prompt content here"));
        Assert.False(LargeDraftPolicy.ShouldAttachAsChip(fortyLines));

        var exactLimit = new string('a', LargeDraftPolicy.MaxInlineUtf8Bytes);
        Assert.False(LargeDraftPolicy.ShouldAttachAsChip(exactLimit));

        var overBytes = new string('a', LargeDraftPolicy.MaxInlineUtf8Bytes + 1);
        Assert.True(LargeDraftPolicy.ShouldAttachAsChip(overBytes));

        var overLines = string.Join("\n", Enumerable.Repeat("x", LargeDraftPolicy.MaxInlineLines + 1));
        Assert.True(LargeDraftPolicy.ShouldAttachAsChip(overLines));

        // 700 KB single-line draft attaches cleanly and composes byte-identical verbatim text.
        var sevenHundredKb = new string('A', 700 * 1024 - 12) + "END-OF-DRAFT";
        Assert.True(LargeDraftPolicy.ShouldAttachAsChip(sevenHundredKb));
        var chip = LargeDraftPolicy.CreateAttachment(sevenHundredKb);
        Assert.Equal(700 * 1024, chip.Utf8ByteCount);
        Assert.Equal(1, chip.LineCount);
        Assert.Equal("700 KB · 1 line", LargeDraftPolicy.FormatSizeSummary(chip.Utf8ByteCount, chip.LineCount));

        var composedVerbatim = LargeDraftPolicy.ComposeMessage("", [chip]);
        var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sevenHundredKb)));
        var actualHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(composedVerbatim)));
        Assert.Equal(expectedHash, actualHash);

        var combined = LargeDraftPolicy.ComposeMessage("Summarize this transcript", [chip]);
        Assert.StartsWith("Summarize this transcript\n\n", combined, StringComparison.Ordinal);
        Assert.EndsWith("END-OF-DRAFT", combined, StringComparison.Ordinal);
    }

    [Fact]
    public void HostedBalanceLine_ReflectsActiveHoldAndPostCancelSettlement()
    {
        var preTurnBalance = new CreditBalance(Total: 1310, Reserved: 0, Available: 1310);
        Assert.Equal(
            "1,310 credits available.",
            HostedBalanceLine.Format(preTurnBalance, null, null, null));

        Assert.Equal(
            "Est. 55–195 credits. 1,310 credits available.",
            HostedBalanceLine.Format(preTurnBalance, null, null, (55, 195)));

        // Active turn before server balance RPC arrives reflects held vs. available immediately.
        var activeTurn = new HostedChatMetadata
        {
            TurnId = Guid.NewGuid().ToString("D"),
            Terminal = false,
            HoldCredits = 1210,
        };
        Assert.Equal(
            "100 credits available (1,210 held).",
            HostedBalanceLine.Format(preTurnBalance, null, activeTurn, (55, 195)));

        // Once server balance refreshes with Reserved = 1210, Available = 100, use server numbers without double-deducting.
        var serverDuringHold = new CreditBalance(Total: 1310, Reserved: 1210, Available: 100);
        Assert.Equal(
            "100 credits available (1,210 held).",
            HostedBalanceLine.Format(serverDuringHold, null, activeTurn, null));

        // Owner testing accounts do not reserve real balance.
        var ownerTesting = new CreditBalance(Total: 1310, Reserved: 0, Available: 1310) { OwnerTesting = true };
        Assert.Equal(
            "1,310 credits available.",
            HostedBalanceLine.Format(ownerTesting, null, activeTurn, null));

        // After cancel settles (46 charged, 595 returned from 641 hold), balance and cancel status both report cleanly.
        var postCancelTurn = new HostedChatMetadata
        {
            TurnId = activeTurn.TurnId,
            Terminal = true,
            HoldCredits = 641,
            LastChargeCredits = 46,
            LastError = "user_cancel",
        };
        var postCancelBalance = new CreditBalance(Total: 1264, Reserved: 0, Available: 1264);
        Assert.Equal(
            "1,264 credits available.",
            HostedBalanceLine.Format(postCancelBalance, null, postCancelTurn, null));

        var cancelWithCharge = HostedAgentConversation.TerminalStatus("canceled", postCancelTurn);
        Assert.Contains("Final charge 46 credits.", cancelWithCharge, StringComparison.Ordinal);
        Assert.Contains("595 held credits returned.", cancelWithCharge, StringComparison.Ordinal);

        // Cancel with 0 charge still reports the returned hold.
        var cancelZeroCharge = HostedAgentConversation.TerminalStatus("canceled", new HostedChatMetadata
        {
            TurnId = activeTurn.TurnId,
            Terminal = true,
            HoldCredits = 641,
            LastChargeCredits = 0,
            LastError = "user_cancel",
        });
        Assert.Contains("No credits charged.", cancelZeroCharge, StringComparison.Ordinal);
        Assert.Contains("641 held credits returned.", cancelZeroCharge, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerationComposerLayout_BoundsHeightForSmallWindowsAndPreservesDefaultAtLargeSizes()
    {
        // Small window (1200x880): fits cleanly below Media library chrome and Timelines without clipping.
        var smallMax = GenerationComposerLayout.ComputeMaxHeight(
            paneHeight: 470,
            siblingHeight: 110,
            reservedLibraryHeight: 148,
            defaultMaxHeight: 320);
        Assert.Equal(212, smallMax);
        Assert.True(smallMax + 110 + 148 <= 470);

        // Large/maximized window (2560x1400): keeps the default 320 DIP cap.
        var largeMax = GenerationComposerLayout.ComputeMaxHeight(
            paneHeight: 920,
            siblingHeight: 110,
            reservedLibraryHeight: 148,
            defaultMaxHeight: 320);
        Assert.Equal(320, largeMax);

        // Very short pane never exceeds pane height or goes negative.
        var tinyMax = GenerationComposerLayout.ComputeMaxHeight(
            paneHeight: 100,
            siblingHeight: 60,
            reservedLibraryHeight: 80,
            defaultMaxHeight: 320);
        Assert.Equal(100, tinyMax);
    }

    [Fact]
    public void EditorWindowTitle_AppendsDevelopmentSuffixOnNonProductionBuildsOnly()
    {
        Assert.Equal("Demo — Development", EditorWindowTitle.Format("Demo", TemnoEnvironment.Development));
        Assert.Equal("Demo • — Development", EditorWindowTitle.Format("Demo •", TemnoEnvironment.Development));
        Assert.Equal("Temno — Development", EditorWindowTitle.Format("", TemnoEnvironment.Development));
        Assert.Equal("Demo — Development", EditorWindowTitle.Format("Demo — Development", TemnoEnvironment.Development));

        Assert.Equal("Demo", EditorWindowTitle.Format("Demo", TemnoEnvironment.Production));
        Assert.Equal("Demo •", EditorWindowTitle.Format("Demo •", TemnoEnvironment.Production));
        Assert.Equal("Temno", EditorWindowTitle.Format(null, TemnoEnvironment.Production));
    }
}
