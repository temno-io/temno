using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.IO;
using Temno.Core.Updates;
using Temno.Environments;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace Temno.App.Controls.Dialogs;

/// <summary>
/// Standalone modal dialogs invoked from the editor shell (Shortcuts, About, Tutorial,
/// MCP Instructions, Feedback, Share, Save As, Timeline Rename/Delete, and External Media Review).
/// </summary>
public static class EditorDialogs
{
    public static nint MainWindowHandle()
        => WinRT.Interop.WindowNative.GetWindowHandle(
            App.MainAppWindow ?? throw new InvalidOperationException("No main window is available."));

    public static async Task CheckForUpdatesAsync(XamlRoot xamlRoot)
    {
        UpdateCheckResult result;
        try { result = await AppUpdateService.Current.CheckAsync(force: true); }
        catch (Exception ex) { await ShowSimpleAsync(xamlRoot, "Check for Updates", ex.Message); return; }
        if (result.Kind == UpdateCheckKind.UpdateAvailable) await AppUpdateService.Current.PromptInstallAsync(xamlRoot);
        else await ShowSimpleAsync(xamlRoot, "Check for Updates", AppUpdateService.FormatStatus(result));
    }

    public static async Task ShowSimpleAsync(XamlRoot xamlRoot, string title, string body)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = body,
            CloseButtonText = "OK",
            XamlRoot = xamlRoot,
        };
        await dialog.ShowAsync();
    }

    public static Task ShowShareUnavailableAsync(XamlRoot xamlRoot)
        => ShowSimpleAsync(
            xamlRoot,
            "Share",
            "There is no system Share sheet for projects on this Windows build.\n\n" +
            "Use File → Reveal project in Explorer, or Export for deliverables.");

    public static async Task ShowShortcutsAsync(XamlRoot xamlRoot)
    {
        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "Keyboard shortcuts";
        dialog.Content = BuildShortcutsContent();
        dialog.CloseButtonText = "Close";
        await dialog.ShowAsync();
    }

    /// <summary>
    /// The shortcut list grouped by what the keys do, with an action column and a key column
    /// that line up. Two columns of groups so the dialog fits the 1366×768 window.
    /// </summary>
    private static UIElement BuildShortcutsContent()
    {
        (string Title, (string Keys, string Action)[] Rows)[] groups =
        [
            ("Transport",
            [
                ("Space", "Play / pause"),
                ("J / K / L", "Step back / pause / step forward"),
                ("← / →", "Step one frame"),
                ("Ctrl+← / →", "Step about one second"),
                ("Home", "Go to start"),
                ("Shift+I / Shift+O", "Go to In / Out mark"),
            ]),
            ("Editing",
            [
                ("B", "Split selection (and linked A/V) at playhead"),
                ("M", "Add marker at playhead"),
                ("Shift+M / Ctrl+Shift+M", "Next / previous marker"),
                ("I / O", "Mark In / Out at playhead"),
                ("X / Shift+X", "Mark clip / clear In and Out"),
                ("C  or  3", "Blade tool — click a clip to cut"),
                ("V  or  1", "Select tool"),
                ("2", "Trim tool"),
                ("Q / W", "Trim start / end to playhead"),
                ("Delete", "Delete selection (ripple when Ripple is on)"),
                ("Shift+E", "Enable / disable selected clip"),
                ("Ctrl+Z", "Undo"),
                ("Ctrl+Y  or  Ctrl+Shift+Z", "Redo"),
                ("Ctrl+L / Ctrl+Shift+L", "Link / unlink selection"),
            ]),
            ("Selection",
            [
                ("A", "Select forward on the current track"),
                ("Shift+A", "Select forward on all tracks"),
                ("Ctrl+scroll", "Zoom the timeline at the pointer"),
                ("Ctrl+=  /  Ctrl+-", "Zoom the timeline in / out"),
                ("Ctrl+0", "Fit timeline to window"),
                ("Shift+scroll  or  Alt+scroll", "Pan the timeline"),
            ]),
            ("Panels",
            [
                ("`", "Maximize the focused panel"),
                ("Esc", "Restore the layout, or leave full screen"),
            ]),
            ("Media library",
            [
                ("F2", "Rename selected media or folder inline"),
                ("Ctrl+A", "Select all visible media"),
                ("Backspace / Alt+↑", "Navigate up one folder"),
                ("Delete", "Remove selected media or folder"),
            ]),
            ("Project",
            [
                ("Ctrl+N", "New project"),
                ("Ctrl+O", "Open project"),
                ("Ctrl+S", "Save"),
                ("Ctrl+I", "Import media"),
                ("Ctrl+M", "Export"),
                ("Ctrl+Shift+E", "Export frame"),
            ]),
        ];

        var columns = new Grid { ColumnSpacing = AppTheme.Spacing.Xl };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Spacing = AppTheme.Spacing.Lg };
        var right = new StackPanel { Spacing = AppTheme.Spacing.Lg };
        Grid.SetColumn(right, 1);
        columns.Children.Add(left);
        columns.Children.Add(right);

        for (var g = 0; g < groups.Length; g++)
        {
            var (title, rows) = groups[g];
            var host = g < 2 ? left : right;
            var section = new StackPanel { Spacing = AppTheme.Spacing.Sm };
            section.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = AppTheme.FontSize.Md,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = AppTheme.Text.SecondaryBrush,
            });
            var table = new Grid { ColumnSpacing = AppTheme.Spacing.Md, RowSpacing = AppTheme.Spacing.Xs };
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (var r = 0; r < rows.Length; r++)
            {
                table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var action = new TextBlock
                {
                    Text = rows[r].Action,
                    FontSize = AppTheme.FontSize.SmMd,
                    Foreground = AppTheme.Text.PrimaryBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetRow(action, r);
                table.Children.Add(action);
                var keys = new Border
                {
                    Background = AppTheme.Background.RaisedBrush,
                    BorderBrush = AppTheme.Border.SubtleBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(AppTheme.Radius.XsSm),
                    Padding = new Thickness(AppTheme.Spacing.Sm, AppTheme.Spacing.Xxs, AppTheme.Spacing.Sm, AppTheme.Spacing.Xxs),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = rows[r].Keys,
                        FontSize = AppTheme.FontSize.Sm,
                        Foreground = AppTheme.Text.PrimaryBrush,
                    },
                };
                Grid.SetRow(keys, r);
                Grid.SetColumn(keys, 1);
                table.Children.Add(keys);
            }
            section.Children.Add(table);
            host.Children.Add(section);
        }

        var body = new StackPanel { Spacing = AppTheme.Spacing.Lg };
        body.Children.Add(columns);
        body.Children.Add(new TextBlock
        {
            Text = "Letter and Delete keys do not run while typing, or from lists and buttons. "
                 + "Space still plays and pauses when the preview or timeline is focused. "
                 + "Ctrl+Z and Ctrl+Y in a text field undo the text, not the timeline.",
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        var windowHeight = App.MainAppWindow?.AppWindow?.Size.Height ?? 800;
        return new ScrollViewer
        {
            Content = body,
            MaxHeight = Math.Clamp(windowHeight - 200, 360, 640),
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    public static async Task ShowAboutAsync(XamlRoot xamlRoot)
    {
        var wordmark = new Image
        {
            Source = new BitmapImage(new Uri("ms-appx:///Assets/TemnoWordmark.png")),
            Width = AppTheme.ComponentSize.WordmarkWidth,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetName(wordmark, "Temno");
        var content = new StackPanel { Spacing = AppTheme.Spacing.SmMd };
        content.Children.Add(wordmark);
        content.Children.Add(AboutLine("Temno for Windows", AppTheme.FontSize.MdLg, AppTheme.Text.PrimaryBrush));
        content.Children.Add(AboutLine(
            AppUpdateService.VersionLine(),
            AppTheme.FontSize.SmMd,
            AppTheme.Text.SecondaryBrush));
        content.Children.Add(AboutLine(
            "Native WinUI 3 + FFmpeg editor\nReads .palmier, writes .temno",
            AppTheme.FontSize.SmMd,
            AppTheme.Text.SecondaryBrush));
        content.Children.Add(AboutLine(
            "© 2026 Temno",
            AppTheme.FontSize.SmMd,
            AppTheme.Text.SecondaryBrush));
        // The GPL's no-warranty terms are in the License the links open; the box does not repeat them (owner, 2026-11-05).
        content.Children.Add(AboutLine(
            "Licensed under the GNU General Public License, version 3.",
            AppTheme.FontSize.SmMd,
            AppTheme.Text.TertiaryBrush));
        content.Children.Add(AboutLinks());
        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "About Temno";
        dialog.Content = content;
        dialog.CloseButtonText = "OK";
        await dialog.ShowAsync();
    }

    private static TextBlock AboutLine(string text, double size, Brush brush)
        => new()
        {
            Text = text,
            FontSize = size,
            Foreground = brush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };

    private static TextBlock AboutLinks()
    {
        var links = new TextBlock
        {
            FontSize = AppTheme.FontSize.SmMd,
            TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetName(links, "About links");
        AddAboutWebLink(links, "Source", UpdateChannelCopy.SourceRepositoryUrl);
        AddAboutFileLink(links, "License", "LICENSE");
        AddAboutFileLink(links, "Notice", "NOTICE");
        AddAboutFileLink(links, "Third-party notices", "THIRD-PARTY-NOTICES.md");
        AddAboutWebLink(links, "Terms", "https://temno.io/terms");
        AddAboutWebLink(links, "Privacy", "https://temno.io/privacy");
        return links;
    }

    private static void AddAboutWebLink(TextBlock host, string label, string url)
    {
        if (host.Inlines.Count > 0)
            host.Inlines.Add(new Run { Text = "  ·  " });
        var link = new Hyperlink { NavigateUri = new Uri(url) };
        link.Inlines.Add(new Run { Text = label });
        host.Inlines.Add(link);
    }

    private static void AddAboutFileLink(TextBlock host, string label, string fileName)
    {
        if (host.Inlines.Count > 0)
            host.Inlines.Add(new Run { Text = "  ·  " });
        var link = new Hyperlink();
        link.Inlines.Add(new Run { Text = label });
        link.Click += async (_, _) =>
        {
            var path = FindAboutFile(fileName);
            if (path is null)
                return;
            try { await OpenInstalledFileAsync(path); }
            catch (Exception ex) { Debug.WriteLine("[temno] About link failed: " + ex.Message); }
        };
        host.Inlines.Add(link);
    }

    private static string? FindAboutFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var hop = 0; hop <= 12 && dir is not null; hop++)
        {
            var candidate = Path.Combine(dir.FullName, fileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        return null;
    }

    private static async Task OpenInstalledFileAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (await Launcher.LaunchFileAsync(file))
                return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[temno] LaunchFileAsync failed: " + ex.Message);
        }

        var name = Path.GetFileName(path);
        if (!name.Contains('.'))
            name += ".txt";
        var tempDir = Path.Combine(Path.GetTempPath(), "Temno");
        Directory.CreateDirectory(tempDir);
        var temp = Path.Combine(tempDir, name);
        File.Copy(path, temp, overwrite: true);
        Process.Start(new ProcessStartInfo { FileName = temp, UseShellExecute = true });
    }

    public static async Task ShowTutorialAsync(XamlRoot xamlRoot)
    {
        var dialog = new ContentDialog
        {
            Title = "Tutorial",
            Content = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text =
                        "1. Import media (+ Import) or drag files into the Media panel.\n" +
                        "2. Drag clips onto the timeline; use Select / Blade tools.\n" +
                        "3. Preview with Space; edit with B (blade), Del, Ctrl+Z.\n" +
                        "4. Toggle Agent from the chat bubble in the title bar.\n" +
                        "5. Export from Export (title bar) or Menu → File → Export…\n" +
                        "6. View → Layout for Default / Media / Vertical presets.\n" +
                        "7. Menu (left) opens the full Mac-style command stack.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                },
                MaxHeight = 360,
            },
            CloseButtonText = "Close",
            XamlRoot = xamlRoot,
        };
        await dialog.ShowAsync();
    }

    public static async Task ShowMcpInstructionsAsync(XamlRoot xamlRoot)
    {
        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "MCP Server";
        dialog.Content = new ScrollViewer
        {
            Content = new McpSetupControl(),
            MaxHeight = 560,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        dialog.CloseButtonText = "Close";
        await dialog.ShowAsync();
    }

    public static async Task ShowFeedbackAsync(XamlRoot xamlRoot)
    {
        object content = "Share feedback with the Temno team via your project channel or repository issues.\nWindows build: native WinUI shell.";
        // Support needs to know a report comes from a build from source, so it carries the About box's version
        // line, in text that can be copied into the report.
        if (!BuildProvenance.Current.IsOfficial)
        {
            content = new TextBlock
            {
                Text = content + "\n" + AppUpdateService.VersionLine(),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
        }
        var dialog = new ContentDialog
        {
            Title = "Send Feedback",
            Content = content,
            PrimaryButtonText = "OK",
            XamlRoot = xamlRoot,
        };
        await dialog.ShowAsync();
    }

    public static async Task<(string Name, string FolderPath)?> PromptSaveAsAsync(XamlRoot xamlRoot, string currentProjectName)
    {
        var nameBox = new TextBox { Text = currentProjectName };
        var dialog = new ContentDialog
        {
            Title = "Save project as",
            Content = nameBox,
            PrimaryButtonText = "Choose folder…",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;

        var name = AppSession.SanitizeProjectName(nameBox.Text);
        if (string.IsNullOrWhiteSpace(name))
            name = "Untitled Project";

        var folderPicker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        folderPicker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(folderPicker, MainWindowHandle());
        var folder = await folderPicker.PickSingleFolderAsync();
        if (folder is null)
            return null;

        return (name, folder.Path);
    }

    public static async Task<StorageFolder?> PickOpenProjectFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        picker.CommitButtonText = "Open Project";
        WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindowHandle());
        return await picker.PickSingleFolderAsync();
    }

    public static async Task<string?> PromptRenameTimelineAsync(XamlRoot xamlRoot, string currentName)
    {
        var box = new TextBox { Text = currentName, MaxLength = 120 };
        var dialog = new ContentDialog
        {
            Title = "Rename timeline",
            Content = box,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            XamlRoot = xamlRoot,
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        return box.Text ?? "";
    }

    public static async Task<bool> ConfirmDeleteTimelineAsync(XamlRoot xamlRoot, string timelineName)
    {
        var dialog = new ContentDialog
        {
            Title = "Delete timeline?",
            Content = $"Delete \"{timelineName}\"? This cannot be undone except via Undo (Ctrl+Z).",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Review list for blocked external media files. Returns the paths the user ticked and allowed
    /// nothing is opened or contacted while showing this dialog.
    /// </summary>
    public static async Task<List<string>> ChooseExternalMediaAsync(XamlRoot xamlRoot, IReadOnlyList<BlockedExternalMedia> blocked)
    {
        var body = new StackPanel { Spacing = AppTheme.Spacing.SmMd, MinWidth = 440, MaxWidth = 560 };
        body.Children.Add(new TextBlock
        {
            Text = "This project names files outside its own folder. Temno has not opened them. "
                + "Allow only files you recognise: once allowed, Temno can play them, copy them into a "
                + "self-contained export, and give them to the agent or a generation provider.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = AppTheme.FontSize.Md,
            Foreground = AppTheme.Text.SecondaryBrush,
        });

        var rows = new List<(CheckBox Box, BlockedExternalMedia Item)>();
        var list = new StackPanel { Spacing = AppTheme.Spacing.MdLg };
        foreach (var item in blocked)
        {
            var details = new StackPanel { Spacing = AppTheme.Spacing.Xxs };
            details.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.FileName) ? item.Path : item.FileName,
                FontSize = AppTheme.FontSize.Md,
                Foreground = AppTheme.Text.PrimaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            details.Children.Add(new TextBlock
            {
                Text = item.Path,
                FontSize = AppTheme.FontSize.SmMd,
                Foreground = AppTheme.Text.SecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            if (ConcernText(item) is { } concern)
            {
                details.Children.Add(new TextBlock
                {
                    Text = concern,
                    FontSize = AppTheme.FontSize.SmMd,
                    Foreground = item.CanAllow ? AppTheme.Status.WarningBrush : AppTheme.Text.TertiaryBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            details.Children.Add(new TextBlock
            {
                Text = $"Called “{item.Name}” in this project · {item.Type}",
                FontSize = AppTheme.FontSize.SmMd,
                Foreground = AppTheme.Text.TertiaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var box = new CheckBox
            {
                Content = details,
                IsChecked = false,
                IsEnabled = item.CanAllow,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                // DESIGN §4: a row that can't be allowed stays visible, greyed at Opacity.Strong.
                Opacity = item.CanAllow ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong,
            };
            AutomationProperties.SetName(box, $"Allow {item.Path}");
            ToolTipService.SetToolTip(box, item.CanAllow ? "Allow this file for this project" : "This file can't be allowed; relink it instead");
            rows.Add((box, item));
            list.Children.Add(box);
        }

        var allowable = rows.Where(r => r.Item.CanAllow).ToList();
        var selectAll = new CheckBox
        {
            Content = allowable.Count == 1 ? "Select the file that can be allowed" : $"Select all {allowable.Count} files that can be allowed",
            IsEnabled = allowable.Count > 0,
        };
        AutomationProperties.SetName(selectAll, "Select all files that can be allowed");
        ToolTipService.SetToolTip(selectAll, "Tick every file in the list that Temno can allow");
        if (allowable.Count > 1)
            body.Children.Add(selectAll);

        body.Children.Add(new ScrollViewer
        {
            Content = list,
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "Allow files outside this project?";
        dialog.Content = body;
        dialog.PrimaryButtonText = "Allow selected";
        dialog.CloseButtonText = "Not now";
        dialog.DefaultButton = ContentDialogButton.Close;
        dialog.IsPrimaryButtonEnabled = false;

        void SyncPrimary() => dialog.IsPrimaryButtonEnabled = rows.Any(r => r.Box.IsChecked == true);
        var syncingAll = false;
        foreach (var (box, _) in rows)
        {
            box.Checked += (_, _) => SyncPrimary();
            box.Unchecked += (_, _) =>
            {
                if (!syncingAll) selectAll.IsChecked = false;
                SyncPrimary();
            };
        }
        selectAll.Checked += (_, _) =>
        {
            syncingAll = true;
            foreach (var (box, _) in allowable) box.IsChecked = true;
            syncingAll = false;
        };
        selectAll.Unchecked += (_, _) =>
        {
            syncingAll = true;
            foreach (var (box, _) in allowable) box.IsChecked = false;
            syncingAll = false;
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return [];
        return rows.Where(r => r.Box.IsChecked == true && r.Item.CanAllow).Select(r => r.Item.Path).Distinct().ToList();
    }

    /// <summary>Second confirmation for chosen external paths that redirect through a link or junction.</summary>
    public static async Task<bool> ConfirmRedirectedExternalMediaAsync(
        XamlRoot xamlRoot,
        IReadOnlyList<(string Path, string? Target)> redirected)
    {
        var body = new StackPanel { Spacing = AppTheme.Spacing.SmMd, MinWidth = 440, MaxWidth = 560 };
        body.Children.Add(new TextBlock
        {
            Text = redirected.Count == 1
                ? "This file is reached through a link or junction. Temno will use the file it leads to:"
                : "These files are reached through a link or junction. Temno will use the files they lead to:",
            TextWrapping = TextWrapping.Wrap,
            FontSize = AppTheme.FontSize.Md,
            Foreground = AppTheme.Text.SecondaryBrush,
        });
        foreach (var (path, target) in redirected)
        {
            var row = new StackPanel { Spacing = AppTheme.Spacing.Xxs };
            row.Children.Add(new TextBlock { Text = path, FontSize = AppTheme.FontSize.SmMd, Foreground = AppTheme.Text.SecondaryBrush, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(new TextBlock { Text = "leads to " + target, FontSize = AppTheme.FontSize.SmMd, Foreground = AppTheme.Status.WarningBrush, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(row);
        }

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = redirected.Count == 1 ? "This file leads somewhere else" : "These files lead somewhere else";
        dialog.Content = new ScrollViewer { Content = body, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.PrimaryButtonText = "Allow anyway";
        dialog.CloseButtonText = redirected.Count == 1 ? "Don't allow it" : "Don't allow these";
        dialog.DefaultButton = ContentDialogButton.Close;
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private static string? ConcernText(BlockedExternalMedia item) => item.Concern switch
    {
        ExternalMediaConcern.NetworkLocation => "On a network location. Allowing it lets Temno connect there.",
        ExternalMediaConcern.TypeMismatch => $"Its file type does not match this {item.Type} media. If it belongs here, relink it from its media row.",
        ExternalMediaConcern.NotAFullPath => "Not a full path on this PC (a Mac path, for example). Relink it from its media row.",
        ExternalMediaConcern.DevicePath => "Not an ordinary file path. Temno never allows these.",
        ExternalMediaConcern.TargetChanged => item.NowLeadsTo is { } now
            ? $"You allowed it before, but it now leads to {now}. Temno won't share it until you allow it again."
            : "You allowed it before, but it now leads somewhere else. Temno won't share it until you allow it again.",
        _ => null,
    };
}
