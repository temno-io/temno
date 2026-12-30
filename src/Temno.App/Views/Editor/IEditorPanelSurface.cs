using Temno.Core.Models;
using Temno.Core.Session;

namespace Temno.App.Views.Editor;

/// <summary>
/// Uniform lifecycle contract implemented by every extracted editor panel surface.
/// Child surfaces never reference sibling panels; cross-panel intents emit typed events
/// mediated solely by <see cref="EditorPage"/>.
/// </summary>
public interface IEditorPanelSurface
{
    void BindSession(ProjectSession? session);
    void RefreshFromSession();
    void SetPlayheadFrame(int frame);
    bool IsLiveGestureActive { get; }
    void FlushPendingEdits();
}

/// <summary>Unified editor commands routed through <c>EditorPage.ExecuteEditorCommand</c>.</summary>
public enum EditorCommand
{
    Home, NewProject, NewFolder, OpenProject, Save, SaveAs, ImportMedia, Export, ExportFrame, Share,
    RevealProject, CloseProject, Settings, Quit, Account, InstallUpdate,
    Undo, Redo, SelectForwardTrack, SelectForwardAll, SplitAtPlayhead, AddMarker, NextMarker, PreviousMarker, DetectShotCuts, DetectAudioMoments, FindSimilarFrames, SplitAtShotCuts, ClearDetectedMarkers,
    MarkIn, MarkOut, MarkClip, ClearInMark, ClearOutMark, ClearMarks, GoToInMark, GoToOutMark,
    TrimStartToPlayhead, TrimEndToPlayhead, DeleteSelection, RippleDeleteSelection,
    ToggleClipEnabled, LinkSelection, UnlinkSelection, RestoreLinkedAudio,
    AddVideoTrack, AddAudioTrack, AddTextAtPlayhead, AddAdjustmentLayer, AddDefaultTransition,
    ToolSelect, ToolTrim, ToolBlade, SetRippleMode, SetOverwriteMode, SetSnapMode,
    ToggleMediaPanel, ToggleInspectorPanel, ToggleAgentPanel, ShowHiddenPanels,
    MaximizeFocusedPanel, RestoreLayout, LayoutDefault, LayoutMedia, LayoutVertical,
    LayoutPreview, ZoomIn, ZoomOut, FitTimeline, ToggleFullScreen,
    Tutorial, Shortcuts, McpInstructions, CheckUpdates, About, Feedback,
}

public enum TimelineTabAction { Add, Activate, Rename, Duplicate, CloseTab, CloseOtherTabs, Delete }

public sealed record TimelineTabActionEventArgs(TimelineTabAction Action, string? TimelineId = null);

public sealed record CaptionOverlayPreviewArgs(
    string Text, TextStyle Style, Transform Transform, TextAnimation? Animation, int CanvasWidth, int CanvasHeight);
