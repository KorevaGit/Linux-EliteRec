# Кодеки для Windows (win-x64)

DLL лежат рядом с `EliteRec.exe`; имена библиотек Linux сопоставляет
`shared/src/EliteRec.Encoding/Native/CodecLibraries.cs`. Все три зависят только от
системных библиотек Windows 10/11 (KERNEL32, msvcrt, UCRT) — распространяемый пакет VC++ не нужен.

| Файл | Версия | Откуда | Лицензия |
|---|---|---|---|
| `libmp3lame.dll` | LAME 3.100 | `build/libmp3lame.64.dll` из NuGet `NAudio.Lame` 2.1.0 | LGPL 2 (динамическая библиотека, исходники — lame.sourceforge.io) |
| `libFLAC.dll` | FLAC 1.5.0 | `Win64/libFLAC.dll` из `flac-1.5.0-win.zip` (github.com/xiph/flac, выпуск 1.5.0) | BSD (`COPYING.flac`) |
| `libopus.dll` | Opus 1.5.2 | собрана из `opus-1.5.2.tar.gz` (downloads.xiph.org), см. ниже | BSD (`COPYING.opus`) |

Opus собран MinGW-w64 (WinLibs, UCRT): готовые сборки из NuGet требуют `VCRUNTIME140.dll`,
которого на чистой Windows 10 может не быть.

```bash
cmake -S . -B build -G "MinGW Makefiles" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON \
  -DOPUS_BUILD_PROGRAMS=OFF -DOPUS_BUILD_TESTING=OFF -DCMAKE_SHARED_LINKER_FLAGS="-static-libgcc -static"
cmake --build build -j8 && strip -o libopus.dll build/libopus.dll
```

Проверка на установленной программе: `EliteRec.exe --check-codecs` (код 0 — все форматы пишутся).
