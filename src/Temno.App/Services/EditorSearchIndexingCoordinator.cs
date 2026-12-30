using Microsoft.UI.Dispatching;
using Temno.App.Controls;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media.Export;
using Temno.Media.Search;

namespace Temno.App.Services;

/// <summary>
/// Owns <see cref="LibraryBackgroundIndexer"/> lifecycle for the active editor window:
/// attaches <see cref="ToolExecutor.BackgroundIndexingStatusProvider"/>, reacts to
/// <see cref="SettingsControl.SearchSettingsChanged"/>, pauses while playback or export runs,
/// and dispatches indexing snapshots back to the Media rail without bloating <c>EditorPage</c>.
/// </summary>
public sealed class EditorSearchIndexingCoordinator : IDisposable
{
    private readonly LibraryBackgroundIndexer _indexer;
    private readonly Func<ProjectSession?> _getSession;
    private readonly Action<LibraryIndexingSnapshot> _onStatus;
    private DispatcherQueue? _dispatcher;
    private volatile bool _isPlaying;
    private bool _attached;

    public EditorSearchIndexingCoordinator(
        Func<ProjectSession?> getSession,
        Action<LibraryIndexingSnapshot> onStatus)
    {
        _getSession = getSession;
        _onStatus = onStatus;
        _indexer = new LibraryBackgroundIndexer(
            () => ToolExecutor.TryGetDefaultVisualSearchService(),
            isBusy: () => _isPlaying || ToolExecutor.ExportQueue.Jobs.Any(j => j.State == ExportJobState.Rendering));
        _indexer.StatusChanged += OnStatusChanged;
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set => _isPlaying = value;
    }

    public void Attach(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        if (_attached) return;
        ToolExecutor.BackgroundIndexingStatusProvider = () => _indexer.Snapshot;
        SettingsControl.SearchSettingsChanged += OnSearchSettingsChanged;
        _attached = true;
    }

    public void Detach()
    {
        if (_attached)
        {
            ToolExecutor.BackgroundIndexingStatusProvider = null;
            SettingsControl.SearchSettingsChanged -= OnSearchSettingsChanged;
            _attached = false;
        }
        _ = _indexer.CancelAndResetAsync();
    }

    public void Schedule(ProjectSession? session, bool resetFirst)
    {
        if (session is null)
        {
            _ = _indexer.CancelAndResetAsync();
            _onStatus(LibraryIndexingSnapshot.Idle);
            return;
        }

        var prefs = UserPreferences.Load();
        if (!prefs.Search.BackgroundIndexingEnabled || !SiglipModelStore.IsTextSearchReady)
        {
            _ = _indexer.CancelAndResetAsync();
            _onStatus(LibraryIndexingSnapshot.Idle);
            return;
        }

        var transfer = session.Resolver.ForTransfer();
        var assets = session.Manifest.Entries
            .Where(e => e.Type is ClipType.video or ClipType.image)
            .Select(e => new VisualSearchAsset(
                e.Id,
                string.IsNullOrWhiteSpace(e.Name) ? e.Id : e.Name,
                e.Type,
                transfer.ResolvePath(e),
                e.Duration))
            .Where(a => !string.IsNullOrWhiteSpace(a.SourcePath) && File.Exists(a.SourcePath))
            .ToList();

        var cacheScope = ToolExecutor.GetVisualSearchCacheScope(session);
        if (resetFirst)
        {
            _ = Task.Run(async () =>
            {
                await _indexer.CancelAndResetAsync().ConfigureAwait(false);
                if (assets.Count > 0)
                    _indexer.EnqueueProject(cacheScope, assets);
            });
        }
        else if (assets.Count > 0)
        {
            _indexer.EnqueueProject(cacheScope, assets);
        }
    }

    private void OnStatusChanged(object? sender, LibraryIndexingSnapshot snapshot)
    {
        try { _dispatcher?.TryEnqueue(() => _onStatus(snapshot)); }
        catch { /* editor page may be unloading */ }
    }

    private void OnSearchSettingsChanged(object? sender, EventArgs e)
    {
        try { _dispatcher?.TryEnqueue(() => Schedule(_getSession(), resetFirst: true)); }
        catch { /* editor page may be unloading */ }
    }

    public void Dispose()
    {
        Detach();
        _indexer.StatusChanged -= OnStatusChanged;
        _indexer.Dispose();
    }
}
