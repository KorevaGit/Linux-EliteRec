# EliteRec — заметки для агентов

- Одно дерево на две платформы: `EliteRec.Linux.slnx` и `EliteRec.Windows.slnx`. Сборка без ошибок и предупреждений
  (`TreatWarningsAsErrors`): `dotnet build EliteRec.Windows.slnx -c Release`, тесты — `dotnet test EliteRec.Windows.slnx -c Release --no-build`
  (на Linux — то же с `EliteRec.Linux.slnx`).
- Платформенное — за `IPlatform` (`src/EliteRec.App/Platform`): Linux — libpulse и D-Bus, Windows — WASAPI
  (`src/EliteRec.Audio.Wasapi`) и Win32. Образец решений для Windows — репозиторий `Win EliteSIP`. Описание — `docs/WINDOWS.md`.
- Установщик Windows: `packaging\windows\build.ps1 -Version X.Y.Z` (Inno Setup 6); пакет Linux: `packaging/build-deb.sh`.
- Окно Windows без мыши проверяется через UI Automation (кнопки доступны по именам: «Записать», «Стоп», «Пауза»);
  журнал ошибок — `%LOCALAPPDATA%\EliteRec\eliterec.log`.
- `PulseRecordingSession` и `WasapiRecordingSession` — парные классы с одинаковой логикой таймлайна: правку в одном переносить в другой.
- Выпуск Windows на прод: `packaging\windows\release.ps1 -Version X.Y.Z -Notes "..."` (ключи `%APPDATA%\EliteRec-release\windows`,
  доступ `%APPDATA%\EliteSIP-release\publish.local.json`). Последний выпуск Windows — 0.1.12. Серверные правки — `elitesip_update`, ветка `dev`.
