using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Evergine.Bindings.ThorVG;
using Temno.Core.Lottie;

namespace Temno.Media.Lottie;

/// <summary>
/// WP-311 native Lottie vector renderer backed by ThorVG 1.1.0 (<c>Evergine.Bindings.ThorVG</c>, MIT).
/// Renders straight-alpha RGBA frames directly at the clip's target pixel resolution so scaled-up
/// animations stay razor sharp in preview, source monitor, thumbnails, MCP inspection, and export.
/// </summary>
public sealed class ThorVgLottieEngine
{
    public static ThorVgLottieEngine Shared { get; } = new(SystemFontIndex.Default);

    private const int DefaultMaxCachedSessions = 16;
    private const uint WorkerThreads = 4;

    private static readonly object EngineInitGate = new();
    private static bool s_engineInitialized;

    private readonly SystemFontIndex _fontIndex;
    private readonly int _maxCachedSessions;
    private readonly FrameBufferPool _framePool = new(FrameBufferPool.DefaultMaxRetainedBytes);

    private readonly object _fontRegisterGate = new();
    private readonly HashSet<string> _registeredFontKeys = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<FileIdentityKey, LottieMetadata> _metadataCache = new();
    private readonly object _sessionCacheGate = new();
    private readonly Dictionary<SessionKey, LinkedListNode<SessionEntry>> _sessionMap = new();
    private readonly LinkedList<SessionEntry> _sessionLru = new();

    public ThorVgLottieEngine(SystemFontIndex? fontIndex = null, int maxCachedSessions = DefaultMaxCachedSessions)
    {
        _fontIndex = fontIndex ?? SystemFontIndex.Default;
        _maxCachedSessions = Math.Max(1, maxCachedSessions);
    }

    /// <summary>Parses and caches Lottie metadata (dimensions, fps, duration, missing fonts, D-4 slots).</summary>
    public LottieMetadata Inspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Lottie path is required.", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("Lottie file not found.", path);

        var id = CaptureIdentity(path);
        return _metadataCache.GetOrAdd(id, key =>
            LottieMetadataParser.ParseFile(key.FullPath, _fontIndex.Resolve));
    }

    /// <summary>
    /// Renders one straight-alpha <c>"rgba"</c> <see cref="VideoFrame"/> at <paramref name="sourceSeconds"/>
    /// and the requested pixel resolution (<paramref name="targetWidth"/> × <paramref name="targetHeight"/>).
    /// </summary>
    public VideoFrame RenderFrame(
        string path,
        double sourceSeconds,
        int targetWidth,
        int targetHeight)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Lottie path is required.", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("Lottie file not found.", path);

        EnsureEngineInitialized();

        var w = Math.Clamp(targetWidth, 1, LottieTiming.MaxRenderDimension);
        var h = Math.Clamp(targetHeight, 1, LottieTiming.MaxRenderDimension);

        var fileId = CaptureIdentity(path);
        var sessionKey = new SessionKey(fileId, w, h);
        var session = GetOrCreateSession(sessionKey);
        try
        {
            var animFrame = (float)LottieTiming.SourceSecondsToFrame(
                sourceSeconds, session.Metadata.Fps, session.Metadata.InPoint, session.Metadata.OutPoint);
            var frame = _framePool.Rent(w, h, "rgba");
            try
            {
                session.RenderFrameInto(animFrame, frame.Data);
                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }
        finally
        {
            session.ReleaseRef();
        }
    }

    /// <summary>
    /// Samples evenly spaced frames across a Lottie animation for <c>inspect_media</c>, matching
    /// Mac <c>LottieVideoGenerator.sampleFrames</c>. Returns straight-alpha frames (caller may
    /// composite over mid-gray for vision models).
    /// </summary>
    public (LottieMetadata Metadata, IReadOnlyList<(int FrameIndex, double SourceSeconds, VideoFrame Frame)> Frames) SampleFrames(
        string path,
        int count,
        int maxDimension = 512,
        double? startSeconds = null,
        double? endSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Lottie path is required.", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("Lottie file not found.", path);

        EnsureEngineInitialized();

        var meta = Inspect(path);
        var (w, h) = LottieTiming.FitWithin(meta.Width, meta.Height, maxDimension);
        var schedule = LottieTiming.SampleFrameSchedule(
            meta.Fps, meta.InPoint, meta.OutPoint, count, startSeconds, endSeconds);

        var fileId = CaptureIdentity(path);
        var session = GetOrCreateSession(new SessionKey(fileId, w, h));
        var frames = new List<(int FrameIndex, double SourceSeconds, VideoFrame Frame)>(schedule.Count);
        try
        {
            foreach (var (idx, sec) in schedule)
            {
                var frame = _framePool.Rent(w, h, "rgba");
                try
                {
                    session.RenderFrameInto(idx, frame.Data);
                }
                catch
                {
                    frame.Dispose();
                    throw;
                }
                frames.Add((idx, sec, frame));
            }
            return (meta, frames);
        }
        catch
        {
            foreach (var (_, _, f) in frames) f.Dispose();
            throw;
        }
        finally
        {
            session.ReleaseRef();
        }
    }

    /// <summary>
    /// Composites a straight-alpha RGBA frame over an opaque solid RGB background (e.g. mid-gray
    /// <c>128,128,128</c> for Mac-parity <c>inspect_media</c> frames, or dark ground for thumbnails).
    /// </summary>
    public static VideoFrame CompositeOverSolid(VideoFrame straightRgba, byte bgR, byte bgG, byte bgB)
        => CompositeOverSolid(straightRgba, bgR, bgG, bgB, pool: null);

    /// <summary>
    /// Pooled overload of <see cref="CompositeOverSolid(VideoFrame, byte, byte, byte)"/> that rents
    /// the destination buffer from <paramref name="pool"/> (or <see cref="Shared"/>'s pool) to avoid
    /// per-frame LOH allocations during Source Monitor playback.
    /// </summary>
    public VideoFrame CompositeOverSolidPooled(VideoFrame straightRgba, byte bgR, byte bgG, byte bgB)
        => CompositeOverSolid(straightRgba, bgR, bgG, bgB, _framePool);

    private static VideoFrame CompositeOverSolid(VideoFrame straightRgba, byte bgR, byte bgG, byte bgB, FrameBufferPool? pool)
    {
        ArgumentNullException.ThrowIfNull(straightRgba);
        var src = straightRgba.Data;
        var length = checked(straightRgba.Width * straightRgba.Height * 4);
        var result = pool is not null
            ? pool.Rent(straightRgba.Width, straightRgba.Height, "rgba")
            : new VideoFrame(straightRgba.Width, straightRgba.Height, new byte[length], "rgba");
        var dst = result.Data;
        for (var i = 0; i < length; i += 4)
        {
            var a = src[i + 3];
            if (a == 255)
            {
                dst[i] = src[i];
                dst[i + 1] = src[i + 1];
                dst[i + 2] = src[i + 2];
                dst[i + 3] = 255;
            }
            else if (a == 0)
            {
                dst[i] = bgR;
                dst[i + 1] = bgG;
                dst[i + 2] = bgB;
                dst[i + 3] = 255;
            }
            else
            {
                var inv = 255 - a;
                dst[i] = (byte)((src[i] * a + bgR * inv + 127) / 255);
                dst[i + 1] = (byte)((src[i + 1] * a + bgG * inv + 127) / 255);
                dst[i + 2] = (byte)((src[i + 2] * a + bgB * inv + 127) / 255);
                dst[i + 3] = 255;
            }
        }
        return result;
    }

    /// <summary>Drops all cached ThorVG render sessions (e.g. after relink or cache clear).</summary>
    public void ClearCache()
    {
        List<ThorVgSession> evicted;
        lock (_sessionCacheGate)
        {
            evicted = _sessionLru.Select(e => e.Session).ToList();
            _sessionLru.Clear();
            _sessionMap.Clear();
        }
        foreach (var s in evicted)
            s.ReleaseRef();
        _metadataCache.Clear();
        _framePool.Clear();
    }

    private ThorVgSession GetOrCreateSession(SessionKey key)
    {
        lock (_sessionCacheGate)
        {
            if (_sessionMap.TryGetValue(key, out var existing))
            {
                _sessionLru.Remove(existing);
                _sessionLru.AddFirst(existing);
                existing.Value.Session.AddRef();
                return existing.Value.Session;
            }
        }

        // Load outside the cache lock so different Lottie files can parse concurrently.
        var loaded = LottieArchiveReader.Read(key.File.FullPath);
        var metadata = _metadataCache.GetOrAdd(key.File, _ =>
            LottieMetadataParser.Parse(loaded.AnimationJsonBytes, loaded.IsDotLottie, _fontIndex.Resolve));

        RegisterResolvedFonts(metadata);
        var sanitizedJson = LottieFontSanitizer.SuppressMissingFontText(loaded.AnimationJsonBytes, metadata);
        var resourceDir = loaded.IsDotLottie ? null : Path.GetDirectoryName(key.File.FullPath);
        var created = ThorVgSession.Create(sanitizedJson, loaded.EmbeddedAssets, resourceDir, metadata, key.Width, key.Height);

        ThorVgSession? toReleaseEvicted = null;
        ThorVgSession result;
        lock (_sessionCacheGate)
        {
            if (_sessionMap.TryGetValue(key, out var raceExisting))
            {
                _sessionLru.Remove(raceExisting);
                _sessionLru.AddFirst(raceExisting);
                raceExisting.Value.Session.AddRef();
                result = raceExisting.Value.Session;
                toReleaseEvicted = created;
            }
            else
            {
                var node = new LinkedListNode<SessionEntry>(new SessionEntry(key, created));
                _sessionLru.AddFirst(node);
                _sessionMap[key] = node;
                created.AddRef(); // one ref for cache, one ref for caller
                result = created;

                while (_sessionMap.Count > _maxCachedSessions && _sessionLru.Last is { } oldest)
                {
                    _sessionLru.RemoveLast();
                    _sessionMap.Remove(oldest.Value.Key);
                    oldest.Value.Session.ReleaseRef();
                }
            }
        }

        toReleaseEvicted?.ReleaseRef();
        return result;
    }

    private void RegisterResolvedFonts(LottieMetadata metadata)
    {
        if (metadata.Fonts.Count == 0) return;

        lock (_fontRegisterGate)
        {
            foreach (var font in metadata.Fonts)
            {
                if (font.HasEmbeddedGlyphs || font.IsMissing || string.IsNullOrWhiteSpace(font.ResolvedPath))
                    continue;
                if (!File.Exists(font.ResolvedPath))
                    continue;

                byte[]? bytes = null;
                var ext = Path.GetExtension(font.ResolvedPath);
                var mime = ext.Equals(".otf", StringComparison.OrdinalIgnoreCase) ? "otf" : "ttf";

                // Register under exact fName (PostScript name) so ThorVG binds the exact style/weight
                // (e.g. "SegoeUI-Bold" vs "SegoeUI") rather than falling back to another weight.
                var aliases = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(font.Name)) aliases.Add(font.Name);
                if (!string.IsNullOrWhiteSpace(font.Family)
                    && !string.Equals(font.Family, font.Name, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(font.Style, "Regular", StringComparison.OrdinalIgnoreCase))
                {
                    aliases.Add(font.Family);
                }

                foreach (var alias in aliases)
                {
                    var cacheKey = $"{alias}|{font.ResolvedPath}";
                    if (!_registeredFontKeys.Add(cacheKey)) continue;

                    bytes ??= File.ReadAllBytes(font.ResolvedPath);
                    unsafe
                    {
                        fixed (byte* pFont = bytes)
                        {
                            _ = ThorVG.tvg_font_load_data(alias, pFont, (uint)bytes.Length, mime, true);
                        }
                    }
                }
            }
        }
    }

    private static void EnsureEngineInitialized()
    {
        if (Volatile.Read(ref s_engineInitialized)) return;
        lock (EngineInitGate)
        {
            if (s_engineInitialized) return;
            var res = ThorVG.tvg_engine_init(WorkerThreads);
            if (res != Tvg_Result.TVG_RESULT_SUCCESS)
                throw new InvalidOperationException($"ThorVG engine initialization failed: {res}");
            s_engineInitialized = true;
        }
    }

    private static FileIdentityKey CaptureIdentity(string path)
    {
        var full = Path.GetFullPath(path);
        var fi = new FileInfo(full);
        return new FileIdentityKey(full, fi.Length, fi.LastWriteTimeUtc.Ticks);
    }

    private readonly record struct FileIdentityKey(string FullPath, long Length, long LastWriteTicks);
    private readonly record struct SessionKey(FileIdentityKey File, int Width, int Height);
    private sealed record SessionEntry(SessionKey Key, ThorVgSession Session);

    private sealed class ThorVgSession
    {
        private readonly object _renderGate = new();
        private readonly int _width;
        private readonly int _height;
        private readonly byte[] _scratchBuffer;
        private readonly GCHandle _bufferPin;
        private readonly GCHandle _assetsHandle;
        private IntPtr _animation;
        private IntPtr _canvas;
        private int _refCount = 1;
        private bool _disposed;

        public LottieMetadata Metadata { get; }

        private ThorVgSession(
            IntPtr animation,
            IntPtr canvas,
            LottieMetadata metadata,
            int width,
            int height,
            byte[] scratchBuffer,
            GCHandle bufferPin,
            GCHandle assetsHandle)
        {
            _animation = animation;
            _canvas = canvas;
            Metadata = metadata;
            _width = width;
            _height = height;
            _scratchBuffer = scratchBuffer;
            _bufferPin = bufferPin;
            _assetsHandle = assetsHandle;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe byte ResolveEmbeddedAsset(nint paint, byte* srcPtr, void* data)
        {
            try
            {
                if (srcPtr == null || data == null) return 0;
                var handle = GCHandle.FromIntPtr((IntPtr)data);
                if (handle.Target is not IReadOnlyDictionary<string, byte[]> embeddedAssets)
                    return 0;

                var src = Marshal.PtrToStringUTF8((IntPtr)srcPtr);
                if (string.IsNullOrWhiteSpace(src)) return 0;

                var norm = src.Replace('\\', '/').TrimStart('/');
                if (!embeddedAssets.TryGetValue(norm, out var imgBytes))
                {
                    var fileName = Path.GetFileName(norm);
                    if (string.IsNullOrEmpty(fileName) || !embeddedAssets.TryGetValue(fileName, out imgBytes))
                        return 0;
                }

                var mime = Path.GetExtension(norm).TrimStart('.').ToLowerInvariant();
                if (mime == "jpeg") mime = "jpg";
                fixed (byte* pImg = imgBytes)
                {
                    return ThorVG.tvg_picture_load_data(paint, pImg, (uint)imgBytes.Length, mime, null, true)
                        == Tvg_Result.TVG_RESULT_SUCCESS ? (byte)1 : (byte)0;
                }
            }
            catch
            {
                return 0;
            }
        }

        public static unsafe ThorVgSession Create(
            byte[] animationJson,
            IReadOnlyDictionary<string, byte[]> embeddedAssets,
            string? resourceDir,
            LottieMetadata metadata,
            int width,
            int height)
        {
            var anim = ThorVG.tvg_lottie_animation_new();
            if (anim == IntPtr.Zero)
                throw new InvalidOperationException("Failed to allocate ThorVG Lottie animation.");

            var pic = ThorVG.tvg_animation_get_picture(anim);
            if (pic == IntPtr.Zero)
            {
                ThorVG.tvg_animation_del(anim);
                throw new InvalidOperationException("Failed to retrieve ThorVG animation picture.");
            }

            GCHandle assetsHandle = default;
            if (embeddedAssets.Count > 0)
            {
                assetsHandle = GCHandle.Alloc(embeddedAssets);
                // C# bool is non-blittable for [UnmanagedCallersOnly]; C bool and byte share the 1-byte AL return ABI.
                delegate* unmanaged[Cdecl]<nint, byte*, void*, byte> resolverFn = &ResolveEmbeddedAsset;
                ThorVG.tvg_picture_set_asset_resolver(
                    pic,
                    (delegate* unmanaged[Cdecl]<nint, byte*, void*, bool>)resolverFn,
                    (void*)GCHandle.ToIntPtr(assetsHandle));
            }

            Tvg_Result loadRes;
            fixed (byte* pJson = animationJson)
            {
                loadRes = ThorVG.tvg_picture_load_data(pic, pJson, (uint)animationJson.Length, "lottie", resourceDir, true);
            }

            if (loadRes != Tvg_Result.TVG_RESULT_SUCCESS)
            {
                ThorVG.tvg_animation_del(anim);
                if (assetsHandle.IsAllocated) assetsHandle.Free();
                throw new InvalidDataException($"ThorVG could not parse Lottie animation ({loadRes}).");
            }

            ThorVG.tvg_picture_set_size(pic, width, height);

            var canvas = ThorVG.tvg_swcanvas_create(Tvg_Engine_Option.TVG_ENGINE_OPTION_DEFAULT);
            if (canvas == IntPtr.Zero)
            {
                ThorVG.tvg_animation_del(anim);
                if (assetsHandle.IsAllocated) assetsHandle.Free();
                throw new InvalidOperationException("Failed to create ThorVG software canvas.");
            }

            var addRes = ThorVG.tvg_canvas_add(canvas, pic);
            if (addRes != Tvg_Result.TVG_RESULT_SUCCESS)
            {
                ThorVG.tvg_canvas_destroy(canvas);
                ThorVG.tvg_animation_del(anim);
                if (assetsHandle.IsAllocated) assetsHandle.Free();
                throw new InvalidOperationException($"ThorVG canvas add failed ({addRes}).");
            }

            var buffer = new byte[checked(width * height * 4)];
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var targetRes = ThorVG.tvg_swcanvas_set_target(
                canvas,
                (uint*)pin.AddrOfPinnedObject(),
                (uint)width,
                (uint)width,
                (uint)height,
                Tvg_Colorspace.TVG_COLORSPACE_ABGR8888S);

            if (targetRes != Tvg_Result.TVG_RESULT_SUCCESS)
            {
                pin.Free();
                ThorVG.tvg_canvas_destroy(canvas);
                ThorVG.tvg_animation_del(anim);
                if (assetsHandle.IsAllocated) assetsHandle.Free();
                throw new InvalidOperationException($"ThorVG canvas set_target failed ({targetRes}).");
            }

            return new ThorVgSession(anim, canvas, metadata, width, height, buffer, pin, assetsHandle);
        }

        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void ReleaseRef()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                DisposeNative();
        }

        public void RenderFrameInto(float animationFrame, byte[] destination)
        {
            lock (_renderGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ThorVG.tvg_animation_set_frame(_animation, animationFrame);
                ThorVG.tvg_canvas_update(_canvas);
                ThorVG.tvg_canvas_draw(_canvas, true);
                ThorVG.tvg_canvas_sync(_canvas);

                Buffer.BlockCopy(_scratchBuffer, 0, destination, 0, _scratchBuffer.Length);
            }
        }

        private void DisposeNative()
        {
            lock (_renderGate)
            {
                if (_disposed) return;
                _disposed = true;
                if (_canvas != IntPtr.Zero)
                {
                    ThorVG.tvg_canvas_destroy(_canvas);
                    _canvas = IntPtr.Zero;
                }
                if (_animation != IntPtr.Zero)
                {
                    ThorVG.tvg_animation_del(_animation);
                    _animation = IntPtr.Zero;
                }
                if (_bufferPin.IsAllocated)
                    _bufferPin.Free();
                if (_assetsHandle.IsAllocated)
                    _assetsHandle.Free();
            }
        }
    }
}
