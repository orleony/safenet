# SafeNet для Windows

SafeNet проверяет внешний IP при открытии панели, при изменении сети и каждые
15 секунд, пока панель открыта. Кнопка «Проверить сейчас» запускает проверку сразу.
Вкладка «Проверка» показывает ответы country.is и Cloudflare для маршрута SafeNet.

Крестик скрывает окно. Открыть панель снова можно по иконке SafeNet в области
уведомлений. Для полного выхода выберите «Выйти из SafeNet» в меню иконки.

## Запуск из исходников

Для запуска на Windows понадобится .NET 10 SDK. Команды выполняются из корня
репозитория. [Скачать .NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

```powershell
dotnet run --project Windows/SafeNet/SafeNet.csproj
```

Команда ниже собирает тестовую версию для Windows x64 в `dist/SafeNet-Windows`.

```powershell
dotnet publish Windows/SafeNet/SafeNet.csproj -c Release -r win-x64 --no-self-contained -o dist/SafeNet-Windows
```

Для запуска такого билда нужен **.NET Desktop Runtime 10**. На Windows ARM64
используйте `win-arm64` и соответствующий Desktop Runtime.
