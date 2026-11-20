using EliteRec.Core.Audio;
using System.Diagnostics;
using Xunit;

namespace EliteRec.Audio.Pulse.Tests;

public class PulseDeviceWatchTests
{
    private static AudioDeviceSnapshot Available() => new([], [], null, null);

    private sealed class Spy
    {
        internal readonly object Gate = new();
        internal readonly List<AudioDeviceSnapshot> Snapshots = [];
        internal readonly List<Exception> Errors = [];

        internal void OnChange(AudioDeviceSnapshot snapshot, IReadOnlyList<AudioDeviceChange> _)
        {
            lock (Gate) Snapshots.Add(snapshot);
        }

        internal void OnError(Exception error)
        {
            lock (Gate) Errors.Add(error);
        }
    }

    private static async Task UntilAsync(Func<bool> condition, TimeSpan limit)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > limit) throw new TimeoutException("Состояние не наступило.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task ServerFailurePublishesUnavailableAndRetries()
    {
        var spy = new Spy();
        using var proceed = new ManualResetEventSlim();
        int calls = 0;
        var watch = new PulseDeviceWatch(spy.OnChange, spy.OnError, () =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("Аудиосервер отключён.");
            proceed.Wait(TimeSpan.FromSeconds(5));
        }, retryMilliseconds: 30);
        try
        {
            await UntilAsync(() => { lock (spy.Gate) return spy.Snapshots.Count > 0; }, TimeSpan.FromSeconds(5));
            lock (spy.Gate)
            {
                var snapshot = Assert.Single(spy.Snapshots);
                Assert.False(snapshot.ServerAvailable);
                Assert.Equal("Аудиосервер отключён.", snapshot.Error);
            }
        }
        finally
        {
            proceed.Set();
            await watch.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnexpectedFailureKeepsRetryingWithoutFakeUnavailable()
    {
        var spy = new Spy();
        using var proceed = new ManualResetEventSlim();
        int calls = 0;
        var watch = new PulseDeviceWatch(spy.OnChange, spy.OnError, () =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new IndexOutOfRangeException("дефект кода");
            proceed.Wait(TimeSpan.FromSeconds(5));
        }, retryMilliseconds: 30);
        try
        {
            // Повтор после не серверного отказа состоялся, и ошибка дошла до наблюдателя.
            await UntilAsync(() => Volatile.Read(ref calls) >= 2, TimeSpan.FromSeconds(5));
            await UntilAsync(() => { lock (spy.Gate) return spy.Errors.Count == 1; }, TimeSpan.FromSeconds(5));
            lock (spy.Gate)
            {
                Assert.IsType<IndexOutOfRangeException>(Assert.Single(spy.Errors));
                // Устройства не объявляются пропавшими: снимок не публиковался.
                Assert.Empty(spy.Snapshots);
            }
        }
        finally
        {
            proceed.Set();
            await watch.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnexpectedFailureKeepsLastSnapshot()
    {
        var spy = new Spy();
        using var proceed = new ManualResetEventSlim();
        int calls = 0;
        var watch = new PulseDeviceWatch(spy.OnChange, spy.OnError, () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                spy.OnChange(Available(), []);
                throw new IndexOutOfRangeException("дефект кода");
            }
            proceed.Wait(TimeSpan.FromSeconds(5));
        }, retryMilliseconds: 30);
        try
        {
            await UntilAsync(() => Volatile.Read(ref calls) >= 2, TimeSpan.FromSeconds(5));
            lock (spy.Gate)
            {
                // Прошлый снимок жив: у UI остаются устройства, хотя worker переживает отказ.
                Assert.Equal(Available(), Assert.Single(spy.Snapshots));
            }
        }
        finally
        {
            proceed.Set();
            await watch.DisposeAsync();
        }
    }
}
