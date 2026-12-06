using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Temno.App.Controls;
using Temno.App.Controls.Editor;

namespace Temno.App.Views.Editor;

public sealed partial class EditorPage
{
    private EditorShellLayoutController CreateLayoutController() => new(new EditorLayoutHost(
        DispatcherQueue, _vm, RootGrid, WorkspaceGrid, MainStack, UpperGrid,
        MainStackCol, SidePreviewSplitterCol, SidePreviewCol,
        MediaCol, MediaSplitterCol, PreviewCol, InspectorSplitterCol, InspectorCol,
        UpperRow, TimelineSplitterRow, TimelineRow,
        AgentPanel, MediaPanel, PreviewPanel, InspectorPanel, TimelinePanel,
        AgentSplitter, MediaSplitter, InspectorSplitter, TimelineSplitter, SidePreviewSplitter,
        () => Preview.ActualWidth,
        () => Timeline.LanesHeight,
        () => { Timeline.Rebuild(); Timeline.EnsurePlayheadVisible(); },
        SyncZoomSliderFromTimeline,
        (media, inspector, agent) => TitleBar.SetPanelVisibility(media, inspector, agent),
        SyncAgentInspectorBanner,
        msg => StatusText.Text = msg));

    private void UpperGrid_SizeChanged(object sender, SizeChangedEventArgs e) => _layout.OnUpperGridSizeChanged();
    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e) => _layout.OnRootGridSizeChanged(e);
    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args) => _layout.OnAppWindowChanged(args);
    private void TitleBar_AgentToggled(object? sender, bool isChecked) => _layout.SetAgentVisible(isChecked);

    private void Panel_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }
            || !Enum.TryParse<EditorShellPanel>(tag, out var panel))
            return;
        _layout.SetFocusedPanel(panel);
        if (panel is not (EditorShellPanel.Timeline or EditorShellPanel.Preview)) return;
        if (EditorKeyboardHelper.FindAncestor<GenerationComposer>(e.OriginalSource) is not null) return;
        var interactive = EditorKeyboardHelper.FindAncestor<ButtonBase>(e.OriginalSource)
            ?? (DependencyObject?)EditorKeyboardHelper.FindAncestor<ScrollBar>(e.OriginalSource);
        if (!e.Handled && interactive is null)
            RestoreEditorKeyboardFocus();
    }
}
