using Temno.Core.IO;
using Temno.Core.Session;
using Xunit;

namespace Temno.Core.Tests;

[Collection("EnvRegistry")]
public sealed class SessionTimelineGateTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData(nameof(ProjectSession.Save))]
    [InlineData(nameof(ProjectSession.RecordBeforeEdit))]
    [InlineData(nameof(ProjectSession.Undo))]
    [InlineData(nameof(ProjectSession.Redo))]
    [InlineData(nameof(ProjectSession.RollbackLastRecord))]
    public void SnapshotWaitsForTheTimelineWriterWithoutDispatching(string operation)
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "gate.temno");
        var session = ProjectSession.CreateNew();
        var initial = session.ActiveTimeline.Id;
        var dispatcher = new RejectDispatcher();
        ProjectHub.ConfigureDispatcher(dispatcher);
        try
        {
            Action run = operation switch
            {
                nameof(ProjectSession.Save) => () => session.Save(path),
                nameof(ProjectSession.RecordBeforeEdit) => session.RecordBeforeEdit,
                nameof(ProjectSession.Undo) => session.Undo,
                nameof(ProjectSession.Redo) => session.Redo,
                nameof(ProjectSession.RollbackLastRecord) => session.RollbackLastRecord,
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };

            Exception? error = null;
            var worker = new Thread(() =>
            {
                try { run(); }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true };

            var added = "";
            var waited = ProjectHub.RunUnderGate(() =>
            {
                Assert.True(TimelineCommands.AddTimeline(session, "Second", null, out added).Ok);
                if (operation == nameof(ProjectSession.Redo)) session.Undo();

                // No sleeps or elapsed-time threshold. A separate thread must park on
                // the held monitor. An unprotected operation instead runs to completion.
                worker.Start();
                Assert.True(SpinWait.SpinUntil(() => !worker.IsAlive ||
                    worker.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Deadline));
                return worker.IsAlive;
            });
            Assert.True(worker.Join(Deadline), "The worker did not finish after release.");
            Assert.Null(error);
            Assert.True(waited, $"{operation} ran through the held timeline gate.");
            Assert.Equal(0, dispatcher.Calls);
            var restored = operation is nameof(ProjectSession.Undo) or nameof(ProjectSession.RollbackLastRecord);
            Assert.Equal(restored ? initial : added, session.ActiveTimeline.Id);
            if (operation == nameof(ProjectSession.Save))
            {
                Assert.Equal(added, ProjectPackage.Read(path).ProjectFile.ActiveTimelineId);
                Assert.False(session.IsDirty);
            }
        }
        finally
        {
            ProjectHub.ConfigureDispatcher(null);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveAndUndoRaceWithAddTimelineWithoutLosingAnEditOrPublishingMixedState()
    {
        const int rounds = 32;
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "race.temno");
        var session = ProjectSession.CreateNew();
        try
        {
            for (var i = 0; i < rounds; i++)
                Assert.True(TimelineCommands.AddTimeline(session, $"Seed {i}", null, out _).Ok);

            // One undo is always available, regardless of who wins each round.
            using var start = new Barrier(3);
            using var stop = new CancellationTokenSource(Deadline);
            Task Participant(Action<int> action) => Task.Factory.StartNew(() =>
            {
                try
                {
                    for (var i = 0; i < rounds; i++)
                    {
                        start.SignalAndWait(stop.Token);
                        action(i);
                    }
                }
                catch
                {
                    stop.Cancel();
                    throw;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            var edit = Participant(i => Assert.True(TimelineCommands.AddTimeline(session, $"New {i}", null, out _).Ok));
            var undo = Participant(_ => session.Undo());
            var save = Participant(_ =>
            {
                session.Save(path);
                var file = ProjectPackage.Read(path).ProjectFile;
                Assert.InRange(file.Timelines.Count, rounds, rounds + 2);
                Assert.Equal(file.Timelines[^1].Id, file.ActiveTimelineId);
                Assert.Equal(file.Timelines.Select(t => t.Id), file.OpenTimelineIds);
            });
            await Task.WhenAll(edit, undo, save).WaitAsync(Deadline);
            Assert.Equal(rounds + 1, session.ProjectFile.Timelines.Count);
            session.Save();
            Assert.Equal(session.ProjectFile.Encode(), ProjectPackage.Read(path).ProjectFile.Encode());
            Assert.False(session.IsDirty);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class RejectDispatcher : IProjectSessionDispatcher
    {
        public int Calls;
        public bool HasThreadAccess => false;

        public T Invoke<T>(Func<T> operation)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("A snapshot must not wait for the UI.");
        }
    }
}
