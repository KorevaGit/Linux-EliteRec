using System.Diagnostics;

namespace EliteRec.Audio.Wasapi;

/// <summary>
/// Шкала сессии в секундах. Stopwatch на Windows — тот же QueryPerformanceCounter, которым WASAPI
/// метит пакеты (в единицах 100 нс), поэтому метка пакета переводится на шкалу без оценки задержки доставки.
/// </summary>
internal sealed class SessionClock
{
    private readonly long _origin = Stopwatch.GetTimestamp();
    internal double Seconds => (Stopwatch.GetTimestamp() - _origin) / (double)Stopwatch.Frequency;
    internal double FromQpc(long hundredNanoseconds) => hundredNanoseconds / 1e7 - _origin / (double)Stopwatch.Frequency;
}
