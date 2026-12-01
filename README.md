# Nokron DPI — графическая оболочка для обходчик DPI (обход DPI)

Оболочка на C# / .NET 8 / WPF для утилиты [обходчик DPI](https://github.com/bol-van/обходчик DPI):
запуск и остановка обхода DPI в один клик, 29 стратегий, автоподбор рабочей,
подбор стратегии под конкретный сайт и под серверы игры Steam, трей, автозапуск.

![скриншот](docs/screenshot.png)

## Возможности

- **Подключение** — большая кнопка, статусы (отключено / подключение / защищено / ошибка),
  выбранная стратегия.
- **Стратегии** — 29 штук: встроенные профили, 21 стратегия из пака
  [оригинальный набор стратегий](https://github.com/Flowseal/оригинальный набор стратегий), свои .bat.
  - «Автоподбор» — перебирает все стратегии по Discord/YouTube/Google и оставляет быстрейшую.
  - «Сайт или сервер» — вставляете адрес, приложение проверяет все стратегии именно на нём.
- **Игры** — читает установленные игры Steam, включает игровой фильтр, ищет серверы игры
  по живым подключениям процесса и подбирает профиль (для UDP-игр включается специальный
  игровой профиль без ipset).
- **Инструменты** — Game Filter (TCP+UDP / TCP / UDP + диапазоны), IPSet Filter,
  обновление ipset-листа и hosts, установка/удаление службы Windows, диагностика (21 проверка),
  тесты доступности, проверка обновлений, замена активных фейков.
- **Настройки / Журнал** — автозапуск, трей, автопереподключение, журнал с таймстампами.
- Тёмная приглушённо-оранжевая тема, анимированный маскот «глаз из кода» (двигается только фон).

## Требования

- Windows 10/11 x64
- .NET 8 Desktop Runtime (для сборки из исходников — .NET 8 SDK)
- Права администратора (winws/WinDivert перехватывают трафик через драйвер)

## Сборка

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

Публикация «всё в одном exe» (внутри payload.zip, распаковывается в %LOCALAPPDATA%\Nokron):

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:EmbedPayload=true -o publish-single
```

## Структура

```
Strategies\      .bat-стратегии (можно добавлять свои)
Lists\           домены и ipset-списки
Fakes\           фейковые пакеты .bin
Services\        NokronService, StrategyTester, SteamLibrary, DiagnosticsService, TrayService…
ViewModels\      MainViewModel (MVVM)
Views\           экраны: Connect, Strategies, Games, Tools, Settings, Log
Styles\          Colors.xaml, Controls.xaml
```

Рядом с exe должны лежать `winws.exe`, `cygwin1.dll`, `WinDivert.dll`, `WinDivert64.sys`.

## Лицензии

Код этого проекта — MIT (см. LICENSE).

В поставке используются сторонние компоненты:

- **обходчик DPI** (winws.exe) — MIT, © bol-van, Flowseal. <https://github.com/bol-van/обходчик DPI>
- **Стратегии оригинальный набор стратегий** — MIT, © Flowseal.
- **WinDivert** (WinDivert.dll / WinDivert64.sys) — LGPLv3 / GPLv3, © Basil (reqrypt.org).

Тексты лицензий — в папке `licenses/` и в файле THIRD-PARTY-NOTICES.txt.

## Дисклеймер

Проект не связан с bol-van, Flowseal и разработчиками WinDivert. Использование — на свой риск
и в рамках законодательства вашей страны.