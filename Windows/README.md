# SafeNet для Windows

Первая версия показывает внешний IP и код страны. Запрос к `api.country.is`
отправляется по кнопке «Проверить IP». Результат зависит от маршрута этого запроса.
Этот этап охватывает только ручную диагностику сети.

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
