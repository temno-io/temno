using Temno.App.ViewModels;
using Temno.Core.Editing;
using Temno.Core.Session;
using Temno.Core.Ui;

namespace Temno.App.Controls.Editor;

/// <summary>Computes the contextual inspector banner displayed inside the Agent panel.</summary>
public static class EditorAgentBannerResolver
{
    public static (string? Title, string? Subtitle, bool IsWarning) Resolve(
        ProjectSession? session,
        bool agentVisible,
        TransitionBlockRef? selectedTransition,
        IReadOnlySet<string> selectedClipIds,
        string? primaryClipId,
        IReadOnlyCollection<string> selectedMediaIds,
        IReadOnlyList<MediaEntryItem> mediaItems)
    {
        if (session is null || !agentVisible) return (null, null, false);

        if (selectedTransition is { } block)
        {
            var title = block.Kind switch
            {
                TransitionBlockKind.FadeIn => "Fade in",
                TransitionBlockKind.FadeOut => "Fade out",
                _ => "Transition",
            };
            return (title, "Transition properties", false);
        }

        if (selectedClipIds.Count > 0)
        {
            var selected = session.ActiveTimeline.Tracks
                .SelectMany(t => t.Clips)
                .Where(c => selectedClipIds.Contains(c.Id))
                .ToList();
            var cls = SelectionSemantics.Classify(
                selected.Select(c => (c.Id, c.MediaType, c.LinkGroupId)).ToList(), primaryClipId);
            if (cls.Kind is SelectionSemantics.Kind.Single or SelectionSemantics.Kind.LinkedPair)
            {
                var targetId = cls.PrimaryId ?? primaryClipId ?? selectedClipIds.First();
                var clip = selected.FirstOrDefault(c => c.Id == targetId);
                var title = clip is not null && !string.IsNullOrWhiteSpace(clip.MediaRef)
                    ? MediaName(session, clip.MediaRef)
                    : clip is not null && !string.IsNullOrWhiteSpace(clip.TextContent)
                        ? clip.TextContent
                        : "Selected clip";
                return (title, "Clip properties", false);
            }
            return ($"{selectedClipIds.Count} clips selected", "Clip properties", false);
        }

        if (selectedMediaIds.Count == 1)
        {
            var id = selectedMediaIds.First();
            var item = mediaItems.FirstOrDefault(m => m.Id == id);
            if (item is not null)
                return (item.Name, item.IsOffline ? "Offline media \u00b7 Relink in Inspector" : "Media properties", item.IsOffline);
        }

        var offlineCount = mediaItems.Count(m => m.IsOffline);
        return offlineCount > 0
            ? (offlineCount == 1 ? "1 offline media file" : $"{offlineCount} offline media files",
               "Relink available in Inspector", true)
            : (null, null, false);
    }

    private static string MediaName(ProjectSession session, string mediaRef)
    {
        var entry = session.Manifest.Entries.FirstOrDefault(e => e.Id == mediaRef);
        return string.IsNullOrWhiteSpace(entry?.Name) ? mediaRef : entry!.Name;
    }
}
