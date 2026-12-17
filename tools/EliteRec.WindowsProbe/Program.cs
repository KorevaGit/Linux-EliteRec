using System.Diagnostics;
using System.Text.Json;
using NAudio.CoreAudioApi;

if (args.Length == 0 || args[0] is not ("devices" or "measure" or "record"))
{
    Console.WriteLine("devices | measure <seconds 1..3600> <report.json> | record <seconds 1..3600> <base path> [mp3|flac|opus|wav]");
    return 0;
}
try
{
    if (args[0] == "devices")
    {
        using var devices = new MMDeviceEnumerator();
        foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
        {
            using var endpoints = devices.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (var device in endpoints)
                using (device) Console.WriteLine($"{flow}\t{device.ID}\t{device.FriendlyName}");
        }
        return 0;
    }
    if (args[0] == "record") return await Record(args);
    if (args.Length != 3 || !int.TryParse(args[1], out int seconds) || seconds < 1 || seconds > 3600)
        throw new ArgumentException("measure <seconds 1..3600> <report.json>");
    // Only metadata is retained. Timing comes from WASAPI, never callback arrival time.
    var results = await Task.WhenAll(
        Task.Run(() => Measure(DataFlow.Capture, seconds)),
        Task.Run(() => Measure(DataFlow.Render, seconds)));
    File.WriteAllText(args[2], JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(Path.GetFullPath(args[2]));
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static object Measure(DataFlow flow, int seconds)
{
    using var enumerator = new MMDeviceEnumerator();
    using var device = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
    using var client = device.CreateAudioClient();
    var format = client.MixFormat;
    client.Initialize(AudioClientShareMode.Shared,
        AudioClientStreamFlags.EventCallback |
        (flow == DataFlow.Render ? AudioClientStreamFlags.Loopback : 0),
        client.DefaultDevicePeriod, 0, format, Guid.Empty);
    using var ready = new EventWaitHandle(false, EventResetMode.AutoReset);
    client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
    var capture = client.AudioCaptureClient;
    var packets = new List<object>();
    int wakeTimeouts = 0;
    var clock = Stopwatch.StartNew();
    client.Start();
    try
    {
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            if (!ready.WaitOne(100)) { wakeTimeouts++; continue; }
            while (capture.GetNextPacketSize() > 0)
            {
                _ = capture.GetBuffer(out int frames, out var flags, out long position, out long qpc);
                try { packets.Add(new { frames, flags = (int)flags, position, qpc100ns = qpc }); }
                finally { capture.ReleaseBuffer(frames); }
            }
        }
    }
    finally { client.Stop(); }
    return new { flow = flow.ToString(), device = device.FriendlyName, id = device.ID,
        sampleRate = format.SampleRate, channels = format.Channels, bits = format.BitsPerSample,
        elapsedSeconds = clock.Elapsed.TotalSeconds, wakeTimeouts, packets };
}

// Запись продуктовой сессией (EliteRec.Audio.Wasapi) с системных устройств: файл и счётчики синхронизации.
static async Task<int> Record(string[] args)
{
    if (args.Length < 3 || !int.TryParse(args[1], out int seconds) || seconds < 1 || seconds > 3600)
        throw new ArgumentException("record <seconds 1..3600> <base path> [mp3|flac|opus|wav]");
    var format = args.Length > 3 ? Enum.Parse<EliteRec.Encoding.RecordingFormat>(args[3], ignoreCase: true) : EliteRec.Encoding.RecordingFormat.Wav;
    var devices = new EliteRec.Audio.Wasapi.WasapiDeviceCatalog().ReadSnapshot();
    var route = EliteRec.Core.Audio.RecordingRoute.For(devices, null, null);
    if (route.MicrophoneSource is null || route.SystemSource is null) throw new InvalidOperationException("Нет системного микрофона или вывода.");
    await using var session = await EliteRec.Audio.Wasapi.WasapiRecordingSession.OpenAsync(route.MicrophoneSource, route.SystemSource);
    await session.StartRecordingAsync(() => new EliteRec.Encoding.RecordingSink(Path.GetFullPath(args[2]), format, mono: true));
    float microphone = 0, system = 0;
    var clock = Stopwatch.StartNew();
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        await Task.Delay(50);
        var live = session.Snapshot;
        if (live.State != EliteRec.Core.Recording.RecordingState.Recording) break;
        microphone = Math.Max(microphone, live.MicrophonePeak); system = Math.Max(system, live.SystemPeak);
    }
    await session.StopRecordingAsync();
    var snapshot = session.Snapshot;
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        snapshot.State, snapshot.Error, files = snapshot.Files?.All, recordedSeconds = snapshot.Duration.TotalSeconds,
        wallSeconds = clock.Elapsed.TotalSeconds, microphonePeak = microphone, systemPeak = system,
        snapshot.Synchronization, snapshot.Capture,
    }, new JsonSerializerOptions { WriteIndented = true }));
    return snapshot.Error is null ? 0 : 1;
}
