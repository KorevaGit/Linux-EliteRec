# Windows W0 probe

Начальная диагностика WASAPI. Не сохраняет аудио: отчёт содержит только ID устройств,
форматы, позиции кадров, QPC в единицах 100 нс и флаги пакетов.
Использует системные устройства роли Multimedia; Render открывается как loopback.

```powershell
dotnet run --project tools/EliteRec.WindowsProbe -c Release -- devices
dotnet run --project tools/EliteRec.WindowsProbe -c Release -- measure 10 report.json
dotnet run --project tools/EliteRec.WindowsProbe -c Release -- record 60 C:\Temp\probe wav
```

На машине разработки выполнен трёхсекундный smoke: оба потока открываются.
Это ещё не приёмка W0. Далее: явный выбор ID, общий старт потоков, нормализация
формата, подключение синхронизатора, стерео WAV и проверка маркерами.
Отсутствие пакетов loopback в тишине и ошибки устройства должны обрабатываться
отдельно; wakeTimeouts сами по себе не означают потерю звука.

`record` пишет продуктовой сессией (`EliteRec.Audio.Wasapi`) с системных устройств стерео- и моно-файл
и печатает счётчики синхронизации — это стенд для часового прогона W0 на живом оборудовании.
