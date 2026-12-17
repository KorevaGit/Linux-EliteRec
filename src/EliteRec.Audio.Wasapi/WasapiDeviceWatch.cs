using EliteRec.Core.Audio;
using NAudio.CoreAudioApi;

namespace EliteRec.Audio.Wasapi;

/// <summary>
/// Уведомления MMDevice — только повод сравнить снимки (как PulseDeviceWatch). Обратный вызов приходит
/// на потоке звуковой службы под её замком, поэтому лишь будит worker; пересборку делает подписчик.
/// Раз в 10 с снимок сверяется и без события: после перезапуска службы звука подписка молчит.
/// </summary>
public sealed class WasapiDeviceWatch : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly Action<AudioDeviceSnapshot, IReadOnlyList<AudioDeviceChange>> _onChange;
    private readonly Action<Exception>? _observerError;
    private readonly WasapiDeviceCatalog _catalog = new();
    private readonly Task _worker;
    private AudioDeviceSnapshot _last = AudioDeviceSnapshot.Unavailable("Ожидание звуковой службы.");
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    public WasapiDeviceWatch(Action<AudioDeviceSnapshot, IReadOnlyList<AudioDeviceChange>> onChange,
        Action<Exception>? observerError = null)
    {
        _onChange = onChange;
        _observerError = observerError;
        _worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Run()
    {
        bool first = true;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                Watch(ref first);
                break;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (WasapiDeviceCatalog.IsAudioFailure(ex))
            {
                Publish(AudioDeviceSnapshot.Unavailable(ex.Message), force: _last.ServerAvailable);
                _stop.Token.WaitHandle.WaitOne(1000);
            }
            catch (Exception ex)
            {
                try { _observerError?.Invoke(ex); } catch { /* Наблюдатель не должен остановить worker. */ }
                _stop.Token.WaitHandle.WaitOne(1000);
            }
        }
    }

    private void Watch(ref bool first)
    {
        using var enumerator = new MMDeviceEnumerator();
        // Сначала подписка, затем первый снимок: событие между ними не потеряется.
        using var client = enumerator.CreateNotificationClient(useSynchronizationContext: false);
        void Wake() { try { _changed.Set(); } catch (ObjectDisposedException) { } }
        client.DeviceAdded += (_, _) => Wake();
        client.DeviceRemoved += (_, _) => Wake();
        client.DeviceStateChanged += (_, _) => Wake();
        client.DefaultDeviceChanged += (_, e) => { if (e.Role == WasapiDeviceCatalog.DefaultRole) Wake(); };
        Publish(_catalog.ReadSnapshot(_stop.Token), force: first);
        first = false;
        while (!_stop.IsCancellationRequested)
        {
            bool changed = _changed.WaitOne(10000);
            if (_stop.IsCancellationRequested) break;
            // Подключение гарнитуры — пачка событий (точка появилась, стала активной, стала умолчанием): ждём, пока улягутся.
            if (changed && _stop.Token.WaitHandle.WaitOne(150)) break;
            _changed.Reset();
            var snapshot = _catalog.ReadSnapshot(_stop.Token);
            if (!snapshot.ServerAvailable) throw new System.Runtime.InteropServices.COMException(snapshot.Error);
            Publish(snapshot);
        }
    }

    private void Publish(AudioDeviceSnapshot current, bool force = false)
    {
        var changes = AudioDeviceChanges.Between(_last, current);
        bool changed = force || changes.Count != 0 || _last.ServerAvailable != current.ServerAvailable || _last.Error != current.Error;
        _last = current;
        if (!changed || _stop.IsCancellationRequested) return;
        try { _onChange(current, changes); }
        catch (Exception ex) { try { _observerError?.Invoke(ex); } catch { /* Наблюдатель не должен остановить worker. */ } }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new ValueTask(_disposeTask ??= StopAsync());
    }

    private async Task StopAsync()
    {
        _stop.Cancel();
        _changed.Set();
        try { await _worker.ConfigureAwait(false); }
        finally { _changed.Dispose(); _stop.Dispose(); }
    }
}
