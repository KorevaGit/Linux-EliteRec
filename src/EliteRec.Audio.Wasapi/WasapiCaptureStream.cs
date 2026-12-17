using System.Runtime.InteropServices;
using EliteRec.Core.Recording;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EliteRec.Audio.Wasapi;

/// <summary>
/// Один поток захвата WASAPI (shared): микрофон или loopback вывода. Вся работа с COM — на своём потоке:
/// открытие, чтение пакетов, закрытие. В микшер уходит моно float 48 кГц с меткой первого отсчёта по QPC
/// пакета, а не по времени пробуждения.
/// </summary>
/// <remarks>
/// Особенности Windows, из-за которых поток устроен так:
/// <list type="bullet">
/// <item>Loopback не присылает пакетов, пока на выводе ничего не играет. Микшер ждёт оба канала, поэтому
/// рядом держится тихий поток воспроизведения (тогда пакеты идут всегда, с настоящими метками), а если он
/// не открылся — тишина достраивается по часам сессии.</item>
/// <item>Отсчёты канала должны идти без дыр: модель часов микшера строится по паре «метка — номер отсчёта».
/// Разрыв между пакетами (флаг DataDiscontinuity, пауза loopback) закрывается тишиной той же длины.</item>
/// <item>Событие готовности для loopback приходит не на всех сборках Windows 10 — ожидание всегда с
/// тайм-аутом, пакеты вычитываются по опросу.</item>
/// </list>
/// </remarks>
internal sealed unsafe class WasapiCaptureStream : IDisposable
{
    private const int Rate = SynchronizedAudioMixer.SampleRate;
    // 2 с в системе: подвисший процесс (антивирус, своп) заберёт накопленное, а не потеряет его.
    private const long BufferDuration = 20_000_000;
    private static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    private readonly SessionClock _clock;
    private readonly SynchronizedAudioMixer _mixer;
    private readonly AudioChannel _channel;
    private readonly string _deviceId;
    private readonly bool _loopback;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _opened = new();
    private readonly CancellationTokenSource _stop = new();
    private float[] _mono = new float[4800], _resampled = new float[4800];
    private double _resamplePosition;
    private float _resampleLast;
    private long _timedFrames, _holes, _untimed;
    private string? _failure;
    private double _lastArrival, _lastSound;
    private readonly double _openedAt;
    // Где должен начаться следующий блок: продолжение канала без дыр и запасная метка, если пакет пришёл без своей.
    private double _nextTime = double.NaN;
    private volatile bool _active;
    /// <summary>Отдавать ли данные в микшер. Новый источник открывается немым и включается при подмене.</summary>
    internal bool Active { get => _active; set => _active = value; }
    internal string? Failure => Volatile.Read(ref _failure);
    internal bool HasTiming => Volatile.Read(ref _timedFrames) > 0;
    internal long Holes => Volatile.Read(ref _holes);
    internal long UntimedFrames => Volatile.Read(ref _untimed);
    internal double ArrivalAge => _clock.Seconds - Volatile.Read(ref _lastArrival);
    /// <summary>Сколько секунд источник присылает ровно нули.</summary>
    internal double SilenceAge => _clock.Seconds - Volatile.Read(ref _lastSound);
    internal bool HeardSound => Volatile.Read(ref _lastSound) > _openedAt;

    private WasapiCaptureStream(SessionClock clock, SynchronizedAudioMixer mixer, AudioChannel channel, string deviceId, bool active)
    {
        _clock = clock; _mixer = mixer; _channel = channel; _deviceId = deviceId; _active = active;
        _loopback = channel == AudioChannel.System;
        // «Данных нет N секунд» считается от открытия, иначе новый источник сразу выглядит умершим.
        _lastArrival = _lastSound = _openedAt = clock.Seconds;
        _thread = new Thread(Run) { IsBackground = true, Name = "EliteRec.Wasapi." + channel, Priority = ThreadPriority.AboveNormal };
    }

    internal static WasapiCaptureStream Open(SessionClock clock, SynchronizedAudioMixer mixer, AudioChannel channel,
        string deviceId, CancellationToken token, bool active = true)
    {
        var capture = new WasapiCaptureStream(clock, mixer, channel, deviceId, active);
        capture._thread.Start();
        try
        {
            if (!capture._opened.Wait(TimeSpan.FromSeconds(10), token)) throw new TimeoutException("Устройство не ответило: " + channel);
            if (capture.Failure is { } failure) throw new InvalidOperationException(failure);
            return capture;
        }
        catch { capture.Dispose(); throw; }
    }

    private void Run()
    {
        MMDevice? device = null;
        AudioClient? client = null, keepAlive = null;
        EventWaitHandle? ready = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDevice(_deviceId);
            if (device.State != DeviceState.Active) throw new InvalidOperationException("Устройство отключено: " + _channel);
            client = device.CreateAudioClient();
            var format = Initialize(client);
            ready = new EventWaitHandle(false, EventResetMode.AutoReset);
            client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
            var capture = client.AudioCaptureClient;
            if (_loopback) keepAlive = OpenKeepAlive(device);
            client.Start();
            _opened.Set();
            var handles = new[] { ready, _stop.Token.WaitHandle };
            while (!_stop.IsCancellationRequested)
            {
                WaitHandle.WaitAny(handles, 20);
                bool any = false;
                while (!_stop.IsCancellationRequested && capture.GetNextPacketSize() > 0)
                {
                    nint buffer = capture.GetBuffer(out int frames, out var flags, out _, out long qpc);
                    try { Accept(buffer, frames, flags, qpc, format); }
                    finally { capture.ReleaseBuffer(frames); }
                    any = true;
                }
                if (keepAlive is not null) FeedSilence(keepAlive);
                if (!any && _loopback) FillIdle();
            }
        }
        catch (Exception ex)
        {
            // Выдернутое устройство, перезапуск службы звука, смена формата в панели звука — всё приходит сюда.
            Volatile.Write(ref _failure, ex is COMException or InvalidCastException
                ? $"Источник звука отключён: {_channel} (0x{ex.HResult:X8})" : ex.Message);
        }
        finally
        {
            _opened.Set();
            foreach (var audio in new[] { client, keepAlive })
            {
                try { audio?.Stop(); } catch (Exception ex) when (IsCleanupFailure(ex)) { }
                try { audio?.Dispose(); } catch (Exception ex) when (IsCleanupFailure(ex)) { }
            }
            try { device?.Dispose(); } catch (Exception ex) when (IsCleanupFailure(ex)) { }
            ready?.Dispose();
        }
    }

    private static bool IsCleanupFailure(Exception ex) => WasapiDeviceCatalog.IsAudioFailure(ex) || ex is InvalidOperationException;

    /// <summary>
    /// Просим у системы сразу float 48 кГц (AUTOCONVERTPCM — пересчёт частоты делает звуковой движок) с числом
    /// каналов устройства, но не больше двух. Драйвер отказал — берём формат устройства как есть и сводим сами.
    /// </summary>
    private WaveFormat Initialize(AudioClient client)
    {
        var mix = client.MixFormat;
        var flags = AudioClientStreamFlags.EventCallback | (_loopback ? AudioClientStreamFlags.Loopback : 0);
        var wanted = WaveFormat.CreateIeeeFloatWaveFormat(Rate, Math.Clamp(mix.Channels, 1, 2));
        try
        {
            client.Initialize(AudioClientShareMode.Shared,
                flags | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality, BufferDuration, 0, wanted, Guid.Empty);
            return wanted;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
        {
            if (!IsFloat(mix) && !(mix.BitsPerSample == 16 && IsPcm(mix)))
                throw new InvalidOperationException($"Формат устройства не поддерживается: {mix.BitsPerSample} бит, {mix.Encoding}");
            client.Initialize(AudioClientShareMode.Shared, flags, BufferDuration, 0, mix, Guid.Empty);
            return mix;
        }
    }

    private static bool IsFloat(WaveFormat format) => format.BitsPerSample == 32 && (format.Encoding == WaveFormatEncoding.IeeeFloat
        || format is WaveFormatExtensible extensible && extensible.SubFormat == FloatSubFormat);

    private static bool IsPcm(WaveFormat format) => format.Encoding == WaveFormatEncoding.Pcm
        || format is WaveFormatExtensible extensible && extensible.SubFormat == PcmSubFormat;

    /// <summary>Тихий поток воспроизведения на том же выводе: пока он открыт, loopback присылает пакеты и в тишине.</summary>
    private static AudioClient? OpenKeepAlive(MMDevice device)
    {
        AudioClient? client = null;
        try
        {
            client = device.CreateAudioClient();
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 10_000_000, 0, client.MixFormat, Guid.Empty);
            FeedSilence(client);
            client.Start();
            return client;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or InvalidCastException)
        {
            // Вывод занят монопольно или драйвер отказал — запись идёт и без него: тишина достраивается по часам.
            try { client?.Dispose(); } catch (COMException) { }
            return null;
        }
    }

    private static void FeedSilence(AudioClient client)
    {
        int frames = client.BufferSize - client.CurrentPadding;
        if (frames <= 0) return;
        var render = client.AudioRenderClient;
        _ = render.GetBuffer(frames);
        render.ReleaseBuffer(frames, AudioClientBufferFlags.Silent);
    }

    private void Accept(nint buffer, int frames, AudioClientBufferFlags flags, long qpc, WaveFormat format)
    {
        if (frames <= 0) return;
        double now = _clock.Seconds;
        Volatile.Write(ref _lastArrival, now);
        var samples = ToMono(buffer, frames, (flags & AudioClientBufferFlags.Silent) != 0, format);
        if (samples.ContainsAnyExcept(0f)) Volatile.Write(ref _lastSound, now);
        if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0 && !double.IsNaN(_nextTime)) _holes++;
        if (!_active) { _nextTime = double.NaN; return; }
        if (samples.IsEmpty) return;

        double? stamp = null;
        if ((flags & AudioClientBufferFlags.TimestampError) == 0 && qpc > 0)
        {
            double time = _clock.FromQpc(qpc), age = now - time;
            // Метка из будущего или старше буфера — драйвер врёт; такой пакет встаёт встык к предыдущему.
            if (age is > -.1 and < 5) stamp = time;
        }
        if (stamp is null) _untimed += samples.Length;
        double first = stamp ?? (double.IsNaN(_nextTime) ? now - samples.Length / (double)Rate : _nextTime);
        if (!double.IsNaN(_nextTime))
        {
            double gap = first - _nextTime;
            // Дольше 5 с канал молчал не по делу (сон компьютера, зависший драйвер): поток пересоздаётся сессией.
            if (gap > 5) throw new InvalidOperationException("Разрыв потока: " + _channel);
            if (gap > .03) PushSilence(_nextTime, (int)(gap * Rate));
        }
        _mixer.Push(_channel, first, samples);
        _timedFrames += samples.Length;
        _nextTime = first + samples.Length / (double)Rate;
    }

    /// <summary>Loopback молчит (ничего не играет, тихий поток не открылся): достраиваем тишину с запасом 100 мс до «сейчас».</summary>
    private void FillIdle()
    {
        double now = _clock.Seconds;
        if (now - Volatile.Read(ref _lastArrival) < .2 && !double.IsNaN(_nextTime)) return;
        if (!_active) { _nextTime = double.NaN; Volatile.Write(ref _lastArrival, now); return; }
        if (double.IsNaN(_nextTime)) _nextTime = now - .15;
        int frames = (int)Math.Min((now - .1 - _nextTime) * Rate, Rate * 2);
        if (frames <= 0) return;
        PushSilence(_nextTime, frames);
        _nextTime += frames / (double)Rate;
        Volatile.Write(ref _lastArrival, now);
    }

    private void PushSilence(double first, int frames)
    {
        Span<float> silence = stackalloc float[960];
        silence.Clear();
        for (int offset = 0; offset < frames; offset += silence.Length)
            _mixer.Push(_channel, first + offset / (double)Rate, silence[..Math.Min(silence.Length, frames - offset)]);
        _timedFrames += frames;
    }

    /// <summary>Пакет устройства → моно float 48 кГц. Стерео усредняется; у многоканального вывода берутся фронты и центр.</summary>
    private ReadOnlySpan<float> ToMono(nint buffer, int frames, bool silent, WaveFormat format)
    {
        if (_mono.Length < frames) _mono = new float[frames];
        var mono = _mono.AsSpan(0, frames);
        int channels = format.Channels;
        if (silent || buffer == 0) mono.Clear();
        else if (format.BitsPerSample == 32)
        {
            var source = new ReadOnlySpan<float>((void*)buffer, frames * channels);
            for (int i = 0; i < frames; i++) mono[i] = Downmix(source.Slice(i * channels, channels));
        }
        else
        {
            var source = new ReadOnlySpan<short>((void*)buffer, frames * channels);
            Span<float> frame = stackalloc float[Math.Min(channels, 3)];
            for (int i = 0; i < frames; i++)
            {
                for (int c = 0; c < frame.Length; c++) frame[c] = source[i * channels + c] / 32768f;
                mono[i] = Downmix(frame);
            }
        }
        return format.SampleRate == Rate ? mono : Resample(mono, format.SampleRate);
    }

    internal static float Downmix(ReadOnlySpan<float> frame) => frame.Length switch
    {
        1 => frame[0],
        2 => (frame[0] + frame[1]) * .5f,
        _ => (frame[0] + frame[1]) * .5f + frame[2] * .7071f,
    };

    /// <summary>Запасной путь (система не дала 48 кГц): линейная интерполяция с памятью между пакетами.</summary>
    private ReadOnlySpan<float> Resample(ReadOnlySpan<float> input, int rate)
    {
        double step = rate / (double)Rate;
        int capacity = (int)(input.Length / step) + 2;
        if (_resampled.Length < capacity) _resampled = new float[capacity];
        int count = 0;
        // Позиция −1…0 — между последним отсчётом прошлого пакета и первым этого.
        for (; _resamplePosition < input.Length - 1; _resamplePosition += step)
        {
            int index = (int)Math.Floor(_resamplePosition);
            float left = index < 0 ? _resampleLast : input[index];
            _resampled[count++] = left + (input[index + 1] - left) * (float)(_resamplePosition - index);
        }
        _resamplePosition -= input.Length;
        _resampleLast = input[^1];
        return _resampled.AsSpan(0, count);
    }

    public void Dispose()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { return; }
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(5));
        _stop.Dispose(); _opened.Dispose();
    }
}
