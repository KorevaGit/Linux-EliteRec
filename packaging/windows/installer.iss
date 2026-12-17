; Установщик EliteRec для Windows 10/11 (x64). Собирается packaging/windows/build.ps1 —
; тот передаёт версию и каталог публикации; руками ISCC не запускают.
;
; Ставится в профиль пользователя без прав администратора (менеджер ставит сам, UAC не нужен):
; программа пишет звук своего сеанса и системных служб не заводит. Администратор может поставить
; на всех пользователей ключом /ALLUSERS.

#define AppName "EliteRec"
#define AppPublisher "EliteSIP"
#define AppExe "EliteRec.exe"

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef PublishDir
  #error PublishDir не задан: установщик собирается только packaging/windows/build.ps1
#endif
#ifndef OutputDir
  #define OutputDir "."
#endif

[Setup]
; Постоянный идентификатор программы: по нему новая версия находит и заменяет прежнюю. Не менять.
AppId={{B4C6D2E7-3F1A-4E8B-9D25-6A7C81F0E934}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 1607 и новее — нижняя граница .NET 10.
MinVersion=10.0.14393
OutputDir={#OutputDir}
OutputBaseFilename=EliteRec-{#AppVersion}-setup
SetupIconFile=..\..\src\EliteRec.App\Assets\eliterec.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
; Запущенную программу закрывает диспетчер перезапуска: она получает запрос завершения, штатно
; дописывает идущую запись (MainWindow.OnShutdownRequested) и выходит. Файлы записи не теряются.
CloseApplications=yes
RestartApplications=no
SetupMutex=EliteRec.Setup
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "autostart"; Description: "Запускать EliteRec при входе в Windows (в области уведомлений)"
Name: "desktopicon"; Description: "Ярлык на рабочем столе"

[InstallDelete]
; Обновление поверх: файлы прежней версии, которых в новой может не быть.
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.deps.json"
Type: files; Name: "{app}\*.runtimeconfig.json"
Type: files; Name: "{app}\createdump.exe"
Type: files; Name: "{app}\*.pdb"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Автозапуск сразу в трей, без окна — как /etc/xdg/autostart в Linux-пакете. HKA: HKCU при установке
; в профиль, HKLM при /ALLUSERS.
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; \
    ValueData: """{app}\{#AppExe}"" --tray"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#AppExe}"; Description: "Запустить {#AppName}"; Flags: nowait postinstall skipifsilent
; Тихая установка (обновление поверх): программа возвращается в трей сама.
Filename: "{app}\{#AppExe}"; Parameters: "--tray"; Flags: nowait; Check: WizardSilent

[UninstallRun]
; Сначала просим закрыться (--quit: запись, если идёт, дописывается), через 5 секунд — снимаем.
Filename: "{app}\{#AppExe}"; Parameters: "--quit"; Flags: runhidden skipifdoesntexist; RunOnceId: "AskAppToClose"
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -Command ""Start-Sleep -Seconds 5"""; \
    Flags: runhidden; RunOnceId: "WaitForAppToClose"
Filename: "{sys}\taskkill.exe"; Parameters: "/IM ""{#AppExe}"" /F"; Flags: runhidden; RunOnceId: "ForceAppToClose"
