; Установщик EliteRec для Windows 10/11 (x64). Собирается packaging/windows/build.ps1 —
; тот передаёт версию и каталог публикации; руками ISCC не запускают.
;
; Ставится в профиль пользователя без прав администратора (менеджер ставит сам, UAC не нужен):
; программа пишет звук своего сеанса и сама себя обновляет. Администратор может поставить на всех
; пользователей ключом /ALLUSERS (в Program Files): тогда обновляет задача SYSTEM «EliteRec\Update»
; (EliteRec.exe --system-update), а «EliteRec\Start» поднимает программу в сеансах пользователей.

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

[Dirs]
; Установка на всех: общий каталог отметок «пишу»/«ставлю» и статуса — пользователи в него пишут;
; установщики задача SYSTEM держит в installer, куда пользователи не пишут.
Name: "{commonappdata}\{#AppName}\updates"; Permissions: users-modify; Check: IsAdminInstallMode
Name: "{commonappdata}\{#AppName}\installer"; Check: IsAdminInstallMode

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
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""$a = New-ScheduledTaskAction -Execute '{app}\{#AppExe}' -Argument '--system-update'; $t = @((New-ScheduledTaskTrigger -AtStartup), (New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Hours 4))); $s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 30); Register-ScheduledTask -Force -TaskPath '\{#AppName}\' -TaskName Update -Action $a -Trigger $t -Settings $s -User 'SYSTEM' -RunLevel Highest | Out-Null; $o = New-Object -ComObject Schedule.Service; $o.Connect(); $o.GetFolder('\{#AppName}').GetTask('Update').SetSecurityDescriptor('D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;AU)', 0)"""; \
    Flags: runhidden; StatusMsg: "Задача обновления..."; Check: IsAdminInstallMode
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""$a = New-ScheduledTaskAction -Execute '{app}\{#AppExe}' -Argument '--tray'; $p = New-ScheduledTaskPrincipal -GroupId 'S-1-5-32-545' -RunLevel Limited; $s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit 0; Register-ScheduledTask -Force -TaskPath '\{#AppName}\' -TaskName Start -Action $a -Principal $p -Settings $s | Out-Null"""; \
    Flags: runhidden; StatusMsg: "Задача запуска..."; Check: IsAdminInstallMode
Filename: "{app}\{#AppExe}"; Description: "Запустить {#AppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser
; Тихая установка (обновление поверх): программа возвращается в трей сама. На всех пользователей установщик
; запущен от SYSTEM — в сеансы пользователей программу возвращает задача «Start».
Filename: "{app}\{#AppExe}"; Parameters: "--tray"; Flags: nowait; Check: WizardSilent and not IsAdminInstallMode
Filename: "{sys}\schtasks.exe"; Parameters: "/Run /TN ""{#AppName}\Start"""; Flags: runhidden; Check: WizardSilent and IsAdminInstallMode

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN ""{#AppName}\Update"""; Flags: runhidden; RunOnceId: "RemoveUpdateTask"; Check: IsAdminInstallMode
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN ""{#AppName}\Start"""; Flags: runhidden; RunOnceId: "RemoveStartTask"; Check: IsAdminInstallMode
; Сначала просим закрыться (--quit: запись, если идёт, дописывается), через 5 секунд — снимаем.
Filename: "{app}\{#AppExe}"; Parameters: "--quit"; Flags: runhidden skipifdoesntexist; RunOnceId: "AskAppToClose"
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -Command ""Start-Sleep -Seconds 5"""; \
    Flags: runhidden; RunOnceId: "WaitForAppToClose"
Filename: "{sys}\taskkill.exe"; Parameters: "/IM ""{#AppExe}"" /F"; Flags: runhidden; RunOnceId: "ForceAppToClose"
