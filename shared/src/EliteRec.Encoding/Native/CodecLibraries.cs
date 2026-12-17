using System.Runtime.InteropServices;

namespace EliteRec.Encoding.Native;

/// <summary>
/// Где искать кодеки. Linux — системные библиотеки по soname (у libFLAC он различается между
/// дистрибутивами); Windows — DLL рядом с программой (packaging/windows/codecs), и только там:
/// поиск по PATH и текущему каталогу подложил бы чужую библиотеку.
/// </summary>
internal static class CodecLibraries
{
    internal const string Lame = "libmp3lame.so.0", Opus = "libopus.so.0", Flac = "libFLAC";
    // Soname различается: Debian 13 — libFLAC.so.14, Ubuntu 24.04 — libFLAC.so.12.
    private static readonly string[] FlacCandidates = ["libFLAC.so.14", "libFLAC.so.12", "libFLAC.so.8", "libFLAC.so"];
    private static readonly object Gate = new();
    private static bool _registered;

    /// <summary>Вызывается из статических конструкторов обёрток — до первого вызова кодека.</summary>
    internal static void Register()
    {
        // Под замком: второй кодек не должен дойти до своего первого вызова раньше, чем сопоставление встанет.
        lock (Gate)
        {
            if (_registered) return;
            NativeLibrary.SetDllImportResolver(typeof(CodecLibraries).Assembly, Resolve);
            _registered = true;
        }
    }

    private static nint Resolve(string name, System.Reflection.Assembly assembly, DllImportSearchPath? path)
    {
        if (OperatingSystem.IsWindows())
        {
            string? file = name switch { Lame => "libmp3lame.dll", Opus => "libopus.dll", Flac => "libFLAC.dll", _ => null };
            return file is not null && NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, file), out nint local) ? local : 0;
        }
        if (name != Flac) return 0;
        foreach (string candidate in FlacCandidates)
            if (NativeLibrary.TryLoad(candidate, assembly, path, out nint handle)) return handle;
        return 0;
    }
}
