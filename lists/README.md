# lists

Списки доменов и IP-подсетей для zapret. В git не хранятся — скачиваются
скриптом `tools/fetch-deps.ps1`.

| Файл | Назначение |
|---|---|
| `list-general.txt` | домены, которые обходим (общий список) |
| `list-general-user.txt` | **свои домены** — добавляйте сюда |
| `list-exclude.txt` | домены-исключения |
| `list-exclude-user.txt` | свои исключения |
| `list-google.txt` | домены Google |
| `ipset-all.txt` | ipset-лист (IP-подсети), обновляется из приложения |
| `ipset-exclude.txt` / `ipset-exclude-user.txt` | исключения по IP |

Строки начинаются с домена или подсети; `#` — комментарий.
Список `ipset-all.txt` обновляется кнопкой «Обновить IPSet-лист» на экране «Инструменты».