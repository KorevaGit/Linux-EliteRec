using EliteRec.Core.Recording;

namespace EliteRec.Audio.Wasapi;

/// <summary>
/// Два потока захвата WASAPI (микрофон и loopback вывода) и отдельный поток таймлайна/записи — Windows-пара
/// PulseRecordingSession: те же команды, пауза, отметки и поведение при пропаже источника. Диск не вызывается
/// из потоков захвата. Источник канала — ID конечной точки MMDevice; для системы — ID вывода.
/// </summary>
public sealed class WasapiRecordingSession : IRecordingSession
{
    private readonly SessionClock _clock = new();
    private readonly SynchronizedAudioMixer _mixer = new();
    private readonly object _streams = new();
    private readonly SemaphoreSlim _switching = new(1, 1);
    private WasapiCaptureStream? _microphone, _system;
    private readonly CancellationTokenSource _stop = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new(), _disposeGate = new();
    private volatile float _microphoneGain = 1, _systemGain = 1;
    private readonly Queue<Command> _commands = new();
    private readonly Task _worker;
    private Task? _disposeTask;
    private IRecordingSink? _sink;
    private RecordingState _state = RecordingState.Preview;
    private RecordingFiles? _files;
    private long _recorded, _nextFrame, _gapFrames;
    private double _lastLoop, _graceUntil;
    private bool _fadeIn, _running = true;
    private string? _failure, _microphoneSource, _systemSource;
    private RecordingSnapshot _snapshot = new(RecordingState.Preview, 0, 0, 0, new(0, 0, 0, 0, 0, 0));
    public void SetMixLevels(float microphone, float system) { _microphoneGain = microphone; _systemGain = system; }

    public RecordingSnapshot Snapshot => Volatile.Read(ref _snapshot);

    private WasapiRecordingSession(string microphoneSource, string systemSource, CancellationToken token)
    {
        WasapiCaptureStream? microphone = null, system = null;
        try
        {
            microphone = WasapiCaptureStream.Open(_clock, _mixer, AudioChannel.Microphone, microphoneSource, token);
            system = WasapiCaptureStream.Open(_clock, _mixer, AudioChannel.System, systemSource, token);
            // Первый пакет микрофона — через период устройства; loopback в тишине достраивается сам.
            double deadline = _clock.Seconds + 5;
            while (!(microphone.HasTiming && system.HasTiming))
            {
                token.ThrowIfCancellationRequested();
                if ((microphone.Failure ?? system.Failure) is { } failure) throw new InvalidOperationException(failure);
                if (_clock.Seconds > deadline) throw new TimeoutException("Устройство не прислало звук.");
                Thread.Sleep(10);
            }
            _microphoneSource = microphoneSource; _systemSource = systemSource;
            _microphone = microphone; _system = system;
            _nextFrame = (long)(_clock.Seconds * 100) * 480;
            _worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch { system?.Dispose(); microphone?.Dispose(); _wake.Dispose(); _stop.Dispose(); _switching.Dispose(); throw; }
    }

    public static Task<WasapiRecordingSession> OpenAsync(string microphoneSource, string systemSource,
        CancellationToken cancellationToken = default) => Task.Run(() => new WasapiRecordingSession(microphoneSource, systemSource, cancellationToken), cancellationToken);

    public Task StartRecordingAsync(Func<IRecordingSink> createSink) => Enqueue(() =>
    {
        if (_state != RecordingState.Preview) throw new InvalidOperationException("Запись уже начата.");
        _sink = createSink(); _files = _sink.Files; _recorded = 0; _gapFrames = 0; _fadeIn = true; _state = RecordingState.Recording;
    });

    public Task PauseAsync() => Enqueue(() =>
    {
        if (_state != RecordingState.Recording) throw new InvalidOperationException("Нет активной записи.");
        _state = RecordingState.Paused;
    }, endsSegment: true);

    public Task ResumeAsync() => Enqueue(() =>
    {
        if (_state != RecordingState.Paused) throw new InvalidOperationException("Запись не на паузе.");
        _fadeIn = true; _state = RecordingState.Recording;
    });

    public Task StopRecordingAsync() => Enqueue(() =>
    {
        if (_state is not (RecordingState.Recording or RecordingState.Paused)) throw new InvalidOperationException("Нет активной записи.");
        var sink = _sink; _sink = null;
        _state = RecordingState.Preview; sink!.Dispose();
    }, endsSegment: true);

    public async Task<bool> SwitchSourceAsync(AudioChannel channel, string? source, string note, bool requireSound = false)
    {
        await _switching.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_running) throw new InvalidOperationException(_failure ?? "Аудиосессия закрыта.");
            bool switched = await Task.Run(() =>
            {
                // Сначала открываем новый (немым): не открылся — старый источник продолжает писать.
                var stream = source is null ? null
                    : WasapiCaptureStream.Open(_clock, _mixer, channel, source, _stop.Token, active: false);
                if (stream is not null && requireSound)
                {
                    // Проба: гарнитура включена, если за 1,5 с прислала хоть что-то кроме нулей.
                    for (int i = 0; i < 150 && !stream.HeardSound && !_stop.IsCancellationRequested; i++) Thread.Sleep(10);
                    if (!stream.HeardSound) { stream.Dispose(); return false; }
                }
                Detach(channel);
                if (stream is null) return true;
                lock (_streams)
                {
                    if (channel == AudioChannel.Microphone) { _microphone = stream; _microphoneSource = source; }
                    else { _system = stream; _systemSource = source; }
                }
                stream.Active = true;
                return true;
            }).ConfigureAwait(false);
            if (!switched) return false;
        }
        finally
        {
            _switching.Release();
            Publish(Snapshot.MicrophonePeak, Snapshot.SystemPeak);
        }
        // Отметка — только об удавшемся переключении, на позиции таймлайна записи.
        await Enqueue(() => _sink?.Mark(Position, note)).ConfigureAwait(false);
        return true;
    }

    private TimeSpan Position => TimeSpan.FromSeconds(_recorded / (double)SynchronizedAudioMixer.SampleRate);

    /// <summary>Закрывает поток канала; до нового источника канал звучит тишиной.</summary>
    private void Detach(AudioChannel channel)
    {
        WasapiCaptureStream? old;
        lock (_streams)
        {
            if (channel == AudioChannel.Microphone) { old = _microphone; _microphone = null; _microphoneSource = null; }
            else { old = _system; _system = null; _systemSource = null; }
        }
        old?.Dispose();
        _mixer.Restart(channel);
    }

    private Task Enqueue(Action action, bool endsSegment = false)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_running || _stop.IsCancellationRequested) return Task.FromException(new InvalidOperationException(_failure ?? "Аудиосессия закрыта."));
            long frame = (long)Math.Ceiling(_clock.Seconds * 100) * 480;
            _commands.Enqueue(new(frame, action, endsSegment, completion));
            _wake.Set();
        }
        return completion.Task;
    }

    private void Run()
    {
        float[] microphone = new float[480], system = new float[480], mix = new float[480];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                _wake.WaitOne(30); // команды будят сразу; сведение идёт с запасом 250 мс
                // Цикл не просыпался дольше 0,5 с — процесс подвис (своп, антивирус, перегруженный ПК). Данные
                // ещё лежат в буфере системы, поэтому «давно не было данных» какое-то время ничего не значит.
                double now = _clock.Seconds;
                if (_lastLoop > 0 && now - _lastLoop > .5) _graceUntil = now + 3;
                _lastLoop = now;
                bool grace = now < _graceUntil;
                WasapiCaptureStream? mic, sys;
                lock (_streams) { mic = _microphone; sys = _system; }
                AudioChannel? lost = null;
                if (mic is not null && !Alive(mic, grace)) lost = AudioChannel.Microphone;
                else if (sys is not null && !Alive(sys, grace)) lost = AudioChannel.System;
                if (lost is { } channel)
                {
                    // Выдернули гарнитуру или источник умолк: запись продолжается, канал — тишина.
                    if (_switching.Wait(0))
                    {
                        try { Detach(channel); }
                        finally { _switching.Release(); }
                        if (_state is RecordingState.Recording or RecordingState.Paused)
                            _sink?.Mark(Position, (channel == AudioChannel.Microphone ? "Микрофон" : "Звук системы") + ": источник пропал");
                        Publish(Snapshot.MicrophonePeak, Snapshot.SystemPeak);
                    }
                    continue;
                }
                // 250 мс запаса для буферов системы и джиттера доставки.
                long ready = (long)((_clock.Seconds - .25) * 48000);
                while (_nextFrame + 480 <= ready && !_stop.IsCancellationRequested)
                {
                    ExecuteCommands();
                    var before = _mixer.Statistics;
                    if (!_mixer.TryRender(_nextFrame, microphone, system)) break;
                    float micPeak = Peak(microphone), sysPeak = Peak(system);
                    if (_state == RecordingState.Recording)
                    {
                        var after = _mixer.Statistics;
                        long missing = Math.Max(after.MissingMicrophoneFrames - before.MissingMicrophoneFrames,
                            after.MissingSystemFrames - before.MissingSystemFrames);
                        // Потерянное (система не отдавала процессу время дольше буферов) — тишина в файле и
                        // строка в файле событий, но не обрыв записи: остальной разговор важнее.
                        if (missing > 0) _gapFrames += missing;
                        else if (_gapFrames > 0)
                        {
                            if (_gapFrames >= 960) _sink!.Mark(Position, $"Пропуск звука {_gapFrames / 48} мс — компьютер не успевал, на этом месте тишина");
                            _gapFrames = 0;
                        }
                        bool fadeOut;
                        lock (_gate) fadeOut = _commands.TryPeek(out var next) && next.EndsSegment && next.Frame <= _nextFrame + 480;
                        Fade(microphone, _fadeIn, fadeOut); Fade(system, _fadeIn, fadeOut); _fadeIn = false;
                        SynchronizedAudioMixer.Mix(microphone, system, mix, _microphoneGain, _systemGain);
                        _sink!.Write(microphone, system, mix); _recorded += 480;
                    }
                    _nextFrame += 480;
                    Publish(micPeak, sysPeak);
                }
            }
        }
        catch (Exception ex) { _failure = ex.Message; _state = RecordingState.Faulted; }
        finally
        {
            try { _sink?.Dispose(); }
            catch (Exception ex) { _failure ??= ex.Message; _state = RecordingState.Faulted; }
            _sink = null;
            lock (_gate)
            {
                _running = false;
                while (_commands.TryDequeue(out var command)) command.Completion.TrySetException(new InvalidOperationException(_failure ?? "Аудиосессия закрыта."));
            }
            Publish(0, 0);
        }
    }

    /// <summary>Поток жив: не упал (устройство на месте) и данные приходят.</summary>
    private static bool Alive(WasapiCaptureStream stream, bool grace) =>
        stream.Failure is null && (grace || stream.ArrivalAge <= 2);

    private void ExecuteCommands()
    {
        while (true)
        {
            Command command;
            lock (_gate)
            {
                if (!_commands.TryPeek(out command!) || command.Frame > _nextFrame) return;
                _commands.Dequeue();
            }
            try { command.Action(); Publish(Snapshot.MicrophonePeak, Snapshot.SystemPeak); command.Completion.SetResult(); }
            catch (Exception ex) { command.Completion.SetException(ex); }
        }
    }

    private void Publish(float microphone, float system) => Volatile.Write(ref _snapshot,
        new(_state, _recorded, microphone, system, _mixer.Statistics, _failure, _files,
            Capture(), _microphoneSource, _systemSource, Silence(AudioChannel.Microphone), Silence(AudioChannel.System)));

    private double Silence(AudioChannel channel)
    {
        lock (_streams) return (channel == AudioChannel.Microphone ? _microphone : _system)?.SilenceAge ?? 0;
    }

    // Счётчики текущих потоков; после переключения начинаются заново. Переполнений у WASAPI нет:
    // потерянное система отмечает разрывом (Holes).
    private CaptureStatistics Capture()
    {
        lock (_streams)
            return new((_microphone?.Holes ?? 0) + (_system?.Holes ?? 0), 0,
                (_microphone?.UntimedFrames ?? 0) + (_system?.UntimedFrames ?? 0));
    }

    private static float Peak(ReadOnlySpan<float> samples)
    {
        float peak = 0; foreach (float sample in samples) peak = Math.Max(peak, Math.Abs(sample)); return peak;
    }

    private static void Fade(Span<float> samples, bool fadeIn, bool fadeOut)
    {
        const int ramp = 240;
        if (fadeIn) for (int i = 0; i < ramp; i++) samples[i] *= i / (float)ramp;
        if (fadeOut) for (int i = 0; i < ramp; i++) samples[^(i + 1)] *= i / (float)ramp;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new ValueTask(_disposeTask ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        try
        {
            if (Snapshot.State is RecordingState.Recording or RecordingState.Paused) await StopRecordingAsync().ConfigureAwait(false);
        }
        finally
        {
            _stop.Cancel(); _wake.Set();
            await _worker.ConfigureAwait(false);
            await _switching.WaitAsync().ConfigureAwait(false);
            lock (_streams) { _system?.Dispose(); _microphone?.Dispose(); _system = _microphone = null; }
            _wake.Dispose(); _stop.Dispose(); _switching.Dispose();
            Volatile.Write(ref _snapshot, Snapshot with { State = RecordingState.Closed });
        }
    }

    private sealed record Command(long Frame, Action Action, bool EndsSegment, TaskCompletionSource Completion);
}
