using System.Globalization;

namespace EliteRec.Updates;

/// <summary>
/// Обмен приложения с обновляльщиком через общий каталог отметок
/// (<see cref="UpdateCoordination.RecordingDirectory"/>), как <c>UpdateExchange</c> EliteSIP:
/// <list type="bullet">
/// <item><c>update-requested</c> — «проверь канал сейчас»: запуск приложения или кнопка
/// «Проверить обновления». На файл смотрит <c>eliterec-updater.path</c> и будит службу,
/// не дожидаясь такта таймера.</item>
/// <item><c>status</c> — последняя строка такта обновляльщика с отметкой времени; её читает
/// окно настроек, чтобы кнопка не выглядела мёртвой.</item>
/// </list>
/// </summary>
/// <remarks>
/// Каталог — <c>1777</c>. Ядро с <c>fs.protected_regular = 2</c> (Mint 22) запрещает открывать
/// с O_CREAT чужой файл в таком каталоге: существующий файл перезаписывается открытием без
/// O_CREAT, новый создаётся с правами 0666 — иначе чужой процесс не смог бы писать после
/// первого. Поддельной отметкой ничего не добиться: обновляльщик ставит только подписанный
/// выпуск, а лишняя проверка канала безвредна.
/// </remarks>
public static class UpdateExchange
{
    /// <summary>«Проверь канал сейчас» — на файл смотрит eliterec-updater.path.</summary>
    public const string RequestName = "update-requested";
    /// <summary>Последняя строка такта обновляльщика с отметкой времени.</summary>
    public const string StatusName = "status";

    private static readonly UnixFileMode Everyone =
        UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    /// <summary>Проверка канала возможна, если общий каталог есть (запуск из пакета).</summary>
    public static bool IsAvailable =>
        Directory.Exists(UpdateCoordination.RecordingDirectory);

    /// <summary>Пишет отметку «проверь канал сейчас». false — запуск не из пакета, отметки нет.</summary>
    public static bool RequestCheck()
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (!IsAvailable) return false;
        string path = Path.Combine(UpdateCoordination.RecordingDirectory, RequestName);
        // O_CREAT на чужом существующем файле ядро отвергнет: сначала попытка дописать без O_CREAT.
        try
        {
            using (new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.Read)) { }
            return true;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Отметка проверки обновлений: " + ex.Message);
            return false;
        }
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                File.SetUnixFileMode(path, Everyone);
            return true;
        }
        catch (IOException)
        {
            // Файл успел создать кто-то другой между попытками — отметка уже стоит.
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException )
        {
            Console.Error.WriteLine("Отметка проверки обновлений: " + ex.Message);
            return false;
        }
    }

    /// <summary>Момент последнего ответа обновляльщика; MinValue — статуса нет.</summary>
    public static DateTime StatusWrittenAt()
    {
        if (!OperatingSystem.IsLinux()) return DateTime.MinValue;
        try { return File.GetLastWriteTime(Path.Combine(UpdateCoordination.RecordingDirectory, StatusName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }

    /// <summary>Последний ответ обновляльщика; null — проверок ещё не было.</summary>
    public static string? ReadStatus()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            return File.ReadAllText(Path.Combine(UpdateCoordination.RecordingDirectory, StatusName)).TrimEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Обновляльщик оставляет ответ такта: строка лога с отметкой времени. Сбои — тихо:
    /// статус не важнее записи, а обновляльщик не должен падать из-за него.</summary>
    /// <remarks>Новый файл (O_EXCL — по ссылке не пойдёт) и переименование поверх: status всегда
    /// принадлежит писавшему (root, 0644), и подложенный менеджером файл в каталоге 1777 подменяется,
    /// а не дописывается.</remarks>
    public static void WriteStatus(string message)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (!IsAvailable) return;
        string path = Path.Combine(UpdateCoordination.RecordingDirectory, StatusName);
        string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        string text = DateTime.Now.ToString("d MMM HH:mm", CultureInfo.CurrentCulture) + " — " + message + "\n";
        try
        {
            using (var file = new FileStream(part, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            }))
                file.Write(System.Text.Encoding.UTF8.GetBytes(text));
            File.Move(part, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Статус обновлений: " + ex.Message);
            try { File.Delete(part); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
