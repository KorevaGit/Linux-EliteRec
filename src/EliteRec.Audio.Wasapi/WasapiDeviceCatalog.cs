using System.Runtime.InteropServices;
using EliteRec.Core.Audio;
using NAudio.CoreAudioApi;

namespace EliteRec.Audio.Wasapi;

/// <summary>
/// Снимок конечных точек MMDevice. Id — непрозрачный ID конечной точки (переживает перезагрузку и
/// переименование); для вывода CaptureSourceId — тот же ID: система пишется loopback-захватом
/// этого вывода. В списке только активные устройства: невоткнутые разъёмы передней панели есть
/// почти на каждом ПК и выбирать их незачем.
/// </summary>
public sealed class WasapiDeviceCatalog : IAudioDeviceCatalog
{
    /// <summary>
    /// «Системное» — обычное устройство по умолчанию (роль Console), как в Win EliteSIP: в параметрах
    /// Windows 10/11 человек выбирает именно его, и туда же по умолчанию играют Zoom и браузер.
    /// Роль «для связи» живёт в старой панели звука, и Windows сама назначает ей новые USB-устройства.
    /// </summary>
    internal const Role DefaultRole = Role.Console;

    public AudioDeviceSnapshot ReadSnapshot(CancellationToken cancellationToken = default)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return new(Devices(enumerator, DataFlow.Capture), Devices(enumerator, DataFlow.Render),
                DefaultId(enumerator, DataFlow.Capture), DefaultId(enumerator, DataFlow.Render));
        }
        catch (Exception ex) when (IsAudioFailure(ex)) { return AudioDeviceSnapshot.Unavailable(ex.Message); }
    }

    private static IReadOnlyList<AudioDevice> Devices(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        var direction = flow == DataFlow.Capture ? AudioDeviceDirection.Capture : AudioDeviceDirection.Render;
        var result = new List<AudioDevice>();
        foreach (var endpoint in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            using (endpoint)
            {
                // Устройство может исчезнуть между перечислением и чтением свойств — пропускаем его, а не весь снимок.
                try { result.Add(new(endpoint.ID, DisplayName(endpoint), direction, true, null, endpoint.ID)); }
                catch (Exception ex) when (IsAudioFailure(ex)) { }
            }
        return result.AsReadOnly();
    }

    private static string DisplayName(MMDevice endpoint)
    {
        string name = endpoint.FriendlyName;
        return string.IsNullOrWhiteSpace(name) ? endpoint.ID : name;
    }

    private static string? DefaultId(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        if (!enumerator.TryGetDefaultAudioEndpoint(flow, DefaultRole, out var endpoint) || endpoint is null) return null;
        using (endpoint) return endpoint.ID;
    }

    /// <summary>Обычные отказы звуковой подсистемы: службы нет, устройство пропало, сеанс без звука.</summary>
    internal static bool IsAudioFailure(Exception ex) => ex is COMException or InvalidComObjectException
        or InvalidCastException or PlatformNotSupportedException or DllNotFoundException or TypeLoadException;
}
