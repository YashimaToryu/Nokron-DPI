# strategies

Здесь лежат `.bat`-стратегии для `winws.exe`. В git они не хранятся —
скачиваются скриптом:

```powershell
pwsh -File tools/fetch-deps.ps1
```

Скрипт забирает 21 стратегию из [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube)
(MIT) и пересчитывает пути на эту структуру папок.

Формат своей стратегии:

```bat
@echo off
cd /d "%~dp0"
"%~dp0..\winws.exe" --wf-tcp=80,443 --wf-udp=443 ^
  --filter-tcp=443 --dpi-desync=fake,split2 --dpi-desync-split-pos=1
```

- `%~dp0..\winws.exe` — движок лежит в корне рядом с `ZapretGUI.exe`;
- `%~dp0..\lists\...` и `%~dp0..\fakes\...` — списки и фейковые пакеты;
- `%GameFilterTCP%` / `%GameFilterUDP%` — подставляются приложением из Game Filter
  (`12` — заглушка, когда фильтр выключен).

Файлы, начинающиеся с `_`, приложением игнорируются.