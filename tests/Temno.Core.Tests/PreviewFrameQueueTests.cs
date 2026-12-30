using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Effects;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

public sealed class PreviewFrameQueueTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(30, 2)]
    [InlineData(60, 4)]
    public async Task ShortDispatcherSlipRecoversQueuedPicturesOneCallbackAtATime(int fps, int lag)
    {
        using var queue = new PreviewFrameQueue(0, 14, 1, 1, fps, (_, _) => Task.FromResult<VideoFrame?>(null));
        await queue.Completion.WaitAsync(Limit);
        Assert.True(queue.TryTake(0, out _, out _));
        var due = 1 + lag;
        for (var next = 1; next <= due; next++)
        {
            Assert.True(queue.TryTake(due, out var frame, out _));
            Assert.Equal(next, frame);
        }
        Assert.False(queue.TryTake(due, out _, out _));
        Assert.True(queue.TryTake(13, out var afterJump, out _));
        Assert.Equal(12, afterJump);
    }

    [Fact]
    public async Task MissingCurrentPictureDoesNotExtendVideoLag()
    {
        using var queue = new PreviewFrameQueue(0, 3, 1, 1, 60, (_, _) => Task.FromResult<VideoFrame?>(null));
        await queue.Completion.WaitAsync(Limit);
        Assert.True(queue.TryTake(3, out var actual, out _));
        Assert.Equal(2, actual);
    }

    [Theory]
    [InlineData(30, 15)]
    [InlineData(60, 18)]
    public async Task FirstPictureCanBeParkedWhileTheOpeningSequenceBuffers(int fps, int lead)
    {
        const int start = 707;
        var pool = new FrameBufferPool();
        var openDecoder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queue = new PreviewFrameQueue(start, start + lead + 1, 1, 1, fps, async (n, token) =>
        {
            if (n == start + 1) await openDecoder.Task.WaitAsync(token);
            if (n == start + lead - 1)
            {
                lastPending.SetResult();
                await release.Task.WaitAsync(token);
            }
            return pool.Rent(1, 1, "bgra");
        });
        await queue.FirstReady.WaitAsync(Limit);
        Assert.False(queue.Primed.IsCompleted);
        Assert.True(queue.TryTake(start, out var first, out var parked));
        Assert.Equal(start, first);
        parked!.Dispose();
        Assert.False(queue.TryTake(start, out _, out _));
        openDecoder.SetResult();
        await lastPending.Task.WaitAsync(Limit);
        await queue.Primed.WaitAsync(Limit);
        Assert.False(queue.Buffered.IsCompleted);
        release.SetResult();
        await queue.Buffered.WaitAsync(Limit);
        for (var i = 1; i < lead; i++)
        {
            Assert.True(queue.TryTake(start + i, out var actual, out var picture));
            Assert.Equal(start + i, actual);
            picture!.Dispose();
        }
    }

    [Fact]
    public async Task CancelDuringFirstReadReleasesBothStartupWaiters()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queue = new PreviewFrameQueue(0, 90, 1, 1, 30, async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
            return null;
        });
        await entered.Task.WaitAsync(Limit);
        Assert.False(queue.FirstReady.IsCompleted);
        queue.Dispose();
        await Task.WhenAll(queue.FirstReady, queue.Primed, queue.Buffered).WaitAsync(Limit);
        Assert.False(queue.TryTake(0, out _, out _));
        release.SetResult();
        await queue.Completion.WaitAsync(Limit);
    }

    [Fact]
    public async Task ShortTailAndFirstReadFailureCannotHangPreparation()
    {
        using var tail = new PreviewFrameQueue(89, 90, 1, 1, 30, (_, _) => Task.FromResult<VideoFrame?>(null));
        await Task.WhenAll(tail.FirstReady, tail.Primed, tail.Buffered).WaitAsync(Limit);
        Assert.True(tail.TryTake(89, out var id, out var empty));
        Assert.Equal(89, id);
        Assert.Null(empty);

        using var failed = new PreviewFrameQueue(0, 90, 1, 1, 30, (_, _) => throw new InvalidDataException());
        await Task.WhenAll(failed.FirstReady, failed.Primed, failed.Buffered).WaitAsync(Limit);
        await Assert.ThrowsAsync<InvalidDataException>(() => failed.Completion.WaitAsync(Limit));
        Assert.False(failed.TryTake(0, out _, out _));
    }

    [Fact]
    public async Task ClockOwnsPresentationAndHeldPicturesAreNeverRecycled()
    {
        var pool = new FrameBufferPool();
        using var queue = new PreviewFrameQueue(2, 8, 1, 1, 30, (frame, token) =>
        {
            var result = pool.Rent(1,1,"bgra");
            result.Data[0] = (byte)frame;
            return Task.FromResult<VideoFrame?>(result);
        });
        await queue.Completion.WaitAsync(Limit);
        Assert.False(queue.TryTake(1, out _, out _));
        Assert.True(queue.TryTake(2, out var id, out var first));
        Assert.Equal(2, id);
        Assert.NotNull(first);
        Assert.False(queue.TryTake(2, out _, out _));
        Assert.True(queue.TryTake(6, out id, out var later));
        using (later)
        {
            Assert.NotNull(later);
            Assert.Equal(5, id);
            Assert.Equal(5, later.Data[0]);
            queue.Dispose();
            Assert.Equal(2, first.Data[0]);
            Assert.Equal(4, pool.RetainedCount);
            first.Dispose();
        }
        Assert.Equal(6, pool.RetainedCount);
    }

    [Fact]
    public async Task DisposingAFullQueueUnblocksItsProducerAndReleasesEveryFrame()
    {
        var pool = new FrameBufferPool();
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var queue = new PreviewFrameQueue(0, 100, 16384, 16384, 60, (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) full.SetResult();
            return Task.FromResult<VideoFrame?>(pool.Rent(1, 1, "bgra"));
        });
        Assert.Equal(1, queue.Capacity);
        await full.Task.WaitAsync(Limit);
        await Task.WhenAll(queue.FirstReady, queue.Primed, queue.Buffered).WaitAsync(Limit);
        Assert.False(queue.Completion.IsCompleted);
        queue.Dispose();
        await queue.Completion.WaitAsync(Limit);
        Assert.Equal(1, calls);
        Assert.Equal(1, pool.RetainedCount);
        Assert.False(queue.TryTake(9, out _, out _));
    }

    [Fact]
    public async Task SupersededInFlightRenderReleasesItsLateResult()
    {
        var pool = new FrameBufferPool();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new PreviewFrameQueue(0, 500, 2000, 1000, 60, async (_, _) =>
        {
            ready.SetResult();
            await release.Task;
            return pool.Rent(1, 1, "bgra");
        });
        await ready.Task.WaitAsync(Limit);
        queue.Dispose();
        release.SetResult();
        await queue.Completion.WaitAsync(Limit);
        Assert.False(queue.TryTake(0, out _, out _));
        Assert.Equal(1, pool.RetainedCount);
    }

    [Fact]
    public async Task GapAndFailureDoNotHangStartupOrFabricatePixels()
    {
        using var queue = new PreviewFrameQueue(0, 50, 1, 1, 60, (frame, _) => frame == 0
            ? Task.FromResult<VideoFrame?>(null) : throw new InvalidDataException("frame unavailable"));
        await queue.Primed.WaitAsync(Limit);
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.Completion.WaitAsync(Limit));
        Assert.True(queue.TryTake(0, out var frame, out var blank));
        Assert.Equal(0, frame);
        Assert.Null(blank);
        Assert.False(queue.TryTake(1, out _, out _));
    }

    [Fact]
    public void ExtraLookaheadRequiresOverlappingVideoAndSpareMemory()
    {
        static Track Video(int at) => new() { Type = ClipType.video, Clips = [
            new Clip { MediaRef = "source", MediaType = ClipType.video, StartFrame = at, DurationFrames = 90 }] };
        var last = Video(90);
        var timeline = new Timeline { Width = 3840, Height = 2160, Tracks = [Video(0), Video(30), last] };
        long Budget(long ram, long free) => PreviewFrameQueue.BufferBudget(timeline, ram << 30, free << 30);
        Assert.Equal(PreviewFrameQueue.Budget, Budget(64, 12));
        last.Clips[0].StartFrame = 89;
        Assert.Equal(1536L << 20, Budget(64, 12));
        Assert.Equal(PreviewFrameQueue.Budget, Budget(64, 4));
        Assert.Equal(PreviewFrameQueue.Budget, Budget(16, 12));
        last.Hidden = true;
        Assert.Equal(PreviewFrameQueue.Budget, Budget(64, 12));
    }

    [Fact]
    public async Task ForwardRecoveryDoesNotDiscardALargeBatchOnEachTick()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new List<int>();
        using var queue = new PreviewFrameQueue(0, 10, 1, 1, 30, async (n, token) =>
        {
            requested.Add(n);
            if (n == 0)
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }
            return null;
        });
        await entered.Task.WaitAsync(Limit);
        Assert.False(queue.TryTake(8, out _, out _));
        release.SetResult();
        await queue.Completion.WaitAsync(Limit);
        Assert.Equal([0, 2, 4, 6, 7, 8, 9], requested);
    }

    [Fact]
    public async Task WindowRemainsBoundedForAnHoursLongCanvas()
    {
        var slots = 0;
        using var queue = new PreviewFrameQueue(0, 60 * 3600 * 8, 3840, 2160, 60,
            (_, _) => Task.FromResult<VideoFrame?>(null), reserve: n => slots = n);
        await queue.Primed.WaitAsync(Limit);
        Assert.Equal(queue.Capacity, slots);
        Assert.InRange(slots * 3840L * 2160 * 4, 1, PreviewFrameQueue.Budget);
        queue.Dispose();
        await queue.Completion.WaitAsync(Limit);
    }

    [Fact]
    public async Task OverlapStartsOnlyAfterSourceConsumptionAndPublishesInOrder()
    {
        var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new FrameBufferPool();
        using var queue = new PreviewFrameQueue(50, 52, 2, 2, 30, async (n, complete, token) =>
        {
            if (n == 50)
            {
                begin.SetResult();
                await sourced.Task.WaitAsync(token);
                complete();
                await release.Task.WaitAsync(token);
            }
            else second.SetResult();
            return pool.Rent(2, 2, "bgra");
        }, null, null);
        await begin.Task.WaitAsync(Limit);
        Assert.False(second.Task.IsCompleted);
        sourced.SetResult();
        await second.Task.WaitAsync(Limit);
        Assert.False(queue.TryTake(50, out _, out _));
        release.SetResult();
        await queue.Completion.WaitAsync(Limit);
        for (var n = 50; n < 52; n++)
        {
            Assert.True(queue.TryTake(n, out var actual, out var picture));
            picture?.Dispose();
            Assert.Equal(n, actual);
        }
        Assert.Equal(2, pool.RetainedCount);
    }

    [Fact]
    public async Task ClockJumpSkipsObsoleteInputsEvenWhenEveryRenderOverlaps()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new List<int>();
        using var queue = new PreviewFrameQueue(0, 92, 1, 1, 30, async (n, complete, token) =>
        {
            requested.Add(n);
            if (n == 0)
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }
            complete();
            await Task.Yield();
            return null;
        }, null, null);
        await entered.Task.WaitAsync(Limit);
        Assert.False(queue.TryTake(90, out _, out _));
        release.SetResult();
        await queue.Completion.WaitAsync(Limit);
        Assert.Equal([0, 90, 91], requested);
        Assert.True(queue.TryTake(90, out var frame, out _));
        Assert.Equal(90, frame);
    }

    [Fact]
    public async Task FailedCompositeReleasesAlreadyDecodedSuccessor()
    {
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new FrameBufferPool();
        using var queue = new PreviewFrameQueue(0, 20, 2, 2, 30, async (n, complete, token) =>
        {
            if (n != 0)
            {
                next.SetResult();
                return pool.Rent(2, 2, "bgra");
            }
            complete();
            await next.Task.WaitAsync(token);
            throw new InvalidDataException("Lost compositor");
        }, null, null);
        await Assert.ThrowsAsync<InvalidDataException>(() => queue.Completion.WaitAsync(Limit));
        Assert.Equal(1, pool.RetainedCount);
        Assert.False(queue.TryTake(1, out _, out _));
    }

    [Fact]
    public void ReservationReusesFreeBuffersWithoutExceedingPoolBudget()
    {
        var pool = new FrameBufferPool(32);
        pool.Reserve(2, 2, 6);
        Assert.Equal(2, pool.RetainedCount);
        pool.Reserve(2, 2, 6);
        Assert.Equal(2, pool.AllocatedCount);
        using var a = pool.Rent(2, 2, "bgra");
        using var b = pool.Rent(2, 2, "bgra");
        Assert.NotSame(a.Data, b.Data);
        Assert.Equal(2, pool.AllocatedCount);
    }

    [Fact]
    public void StableMasksReuseOnlyTheOriginalLeaseAndGeometry()
    {
        var pool = new FrameBufferPool(256);
        var renderer = new CpuEffectsRenderer { OutputPool = pool };
        using var cache = new MaskedStillCache();
        var input = pool.Rent(4,4,"rgba");
        Array.Fill(input.Data,(byte)255);
        var mask = new Mask { Shape = Mask.ShapeRectangle, Opacity = .5 };
        var space = MaskSpace.Whole(4,4);
        using var a = cache.Render(renderer,input,[mask],0,space);
        using var b = cache.Render(renderer,input,[mask],1,space);
        Assert.Same(a.Data,b.Data);
        Assert.True(b.BorrowedStill);
        Assert.All(input.Data,x => Assert.Equal(255,x));
        mask.Opacity = 1;
        using var c = cache.Render(renderer,input,[mask],2,space);
        Assert.NotSame(b.Data,c.Data);
        input.Dispose();
        using var replaced = pool.Rent(4,4,"rgba");
        Assert.Same(input.Data,replaced.Data);
        Array.Fill(replaced.Data,(byte)0);
        using var d = cache.Render(renderer,replaced,[mask],2,space);
        Assert.NotSame(c.Data,d.Data);
        Assert.All(d.Data,x => Assert.Equal(0,x));
    }
}
