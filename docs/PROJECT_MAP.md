# Карта проекта SV FIXER PC

SV FIXER PC состоит из Windows-приложения на WPF, сетевой библиотеки .NET и двух вариантов упаковки для Windows x64. Консольная утилита замеров и регрессионные тесты используют ту же сетевую библиотеку.

```mermaid
flowchart LR
    EXE[Лаунчер EXE] --> WPF[Приложение WPF]
    MSI[Установщик MSI] --> WPF
    WPF --> NET[Библиотека Ronet.Network]
    PROBE[Утилита ronet-probe] --> NET
    TEST[Регрессионные тесты .NET] --> NET
    WPF -. включает .-> EXT[Расширение Roblox]
    WPF -. включает .-> ENGINE[Компоненты zapret и WinDivert]
```

## Расположение кода

| Папка | Ответственность и точки входа |
| --- | --- |
| `desktop/` | [Проект WPF](../desktop/ronet111.csproj). [App.xaml.cs](../desktop/App.xaml.cs) обрабатывает запуск, выбор каталога данных и запуск помощника. [MainWindow.xaml](../desktop/MainWindow.xaml) задаёт окно приложения. Обработчики окна находятся в `MainWindow.xaml.cs` и файлах `MainWindow.*.cs`. |
| `desktop/Assets/` | Иконки, шрифты и векторные ресурсы WPF. Лаунчер также берёт отсюда иконку и два шрифта. |
| `desktop/RobloxExtension/` | Ресурсы браузерного расширения из трёх файлов. Они встраиваются в сборку WPF и извлекаются при установке расширения. [RobloxExtension.cs](../desktop/RobloxExtension.cs). |
| `network/` | [Библиотека Ronet.Network](../network/Ronet.Network.csproj). Управление сетевым движком, хранение профилей, обнаружение адаптеров, DNS, маршрутизация и проверка доступности сервисов. |
| `engine/` | Бинарные зависимости и данные движка. Проект WPF переносит их в каталог `zapret/` в выходной сборке. [Сведения о компонентах](../engine/NOTICE.txt). |
| `installer/` | [Сборка EXE](../installer/build-portable.ps1) публикует WPF-приложение в один файл со встроенным .NET и упаковывает его в [C++-лаунчер](../installer/portable.cpp). [Сборка MSI](../installer/build.ps1) передаёт опубликованные файлы [проекту WiX](../installer/ronet111.wxs). |
| `tests/` | [Проверки .NET](../tests/Ronet.Network.Tests/Program.cs) покрывают сетевую библиотеку и отдельные службы приложения. [Тесты JavaScript](../tests/roblox-extension/servers.test.cjs) проверяют логику браузерного расширения. |
| `tools/ronet-probe/` | [Консольная утилита](../tools/ronet-probe/Program.cs) для диагностики и сравнительных замеров. |
| `.github/workflows/` | [Проверки Windows](../.github/workflows/windows.yml) собирают проекты, запускают тесты и сохраняют MSI. [Workflow выпуска](../.github/workflows/release.yml) сначала запускает эти проверки, затем сверяет тег и публикует EXE с SHA-256. |
| `docs/` | Карта проекта и скриншоты для README. |

## Где искать по задаче

| Задача | Файлы |
| --- | --- |
| Установка, перенос старой версии, удаление | [SetupWindow.xaml.cs](../desktop/SetupWindow.xaml.cs), [Installation.cs](../desktop/Installation.cs), [Installation.Upgrade.cs](../desktop/Installation.Upgrade.cs), [SetupShutdown.cs](../desktop/SetupShutdown.cs) |
| Запуск, повторный запуск и трей | [App.xaml.cs](../desktop/App.xaml.cs), [SingleInstance.cs](../desktop/SingleInstance.cs), [TrayIcon.cs](../desktop/TrayIcon.cs) |
| Обновления из GitHub Releases | [Updater.cs](../desktop/Updater.cs), [MainWindow.Updates.cs](../desktop/MainWindow.Updates.cs) |
| Результаты проверок и отчёт для поддержки | [Diagnostics.cs](../network/Diagnostics.cs), [MainWindow.Diagnostics.cs](../desktop/MainWindow.Diagnostics.cs), [MainWindow.SupportTelegram.cs](../desktop/MainWindow.SupportTelegram.cs), [SupportReport.cs](../desktop/SupportReport.cs) |
| Журнал приложения | [MainWindow.Journal.cs](../desktop/MainWindow.Journal.cs), [DiagnosticJournal.cs](../desktop/DiagnosticJournal.cs) |
| Настройки сети и проверка адаптеров | [Profiles.cs](../network/Profiles.cs), [NetworkDiscovery.cs](../network/NetworkDiscovery.cs), [Routing.cs](../network/Routing.cs), [DnsFix.cs](../network/DnsFix.cs) |
| Поиск игр и расширение Roblox | [RobloxGames.cs](../desktop/RobloxGames.cs), [RobloxExtensionWindow.xaml](../desktop/RobloxExtensionWindow.xaml), [RobloxExtension.cs](../desktop/RobloxExtension.cs) |

## Каталоги сборки и данных

| Путь | Содержимое |
| --- | --- |
| `desktop/bin/Release/net10.0-windows/` | Сборка приложения для разработки и каталог `zapret/`, который используется при проверке пакета движка. |
| `artifacts/portable/` и `artifacts/installers/` | Каталоги сборки EXE и MSI по умолчанию. |
| `%LOCALAPPDATA%/ronet111/` | Состояние установки `install.json` и каталог данных по умолчанию. При наличии маркера `ronet111.portable` профиль и журналы хранятся в `data/` рядом с EXE. |
| `%LOCALAPPDATA%/SV-FIXER-PC/crash.log` | Журнал аварийного запуска и необработанных ошибок. |

Команды сборки, тестов и проверки установщиков перед публикацией собраны в [инструкции по выпуску](../installer/README.md#выпуск-версии).

## Источник бинарных зависимостей

Содержимое `winws.exe`, `WinDivert.dll`, `WinDivert64.sys` и `cygwin1.dll` совпадает с файлами в `bin/` репозитория Flowseal по Git-хешам. [Снимок каталога `bin/` Flowseal](https://github.com/Flowseal/zapret-discord-youtube/tree/176f56dc3f11ce5915c26abcdde903f93d835b64/bin).
