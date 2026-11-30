using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace SafeNet;

public partial class MainWindow
{
    private readonly CancellationTokenSource updateLifetime = new();
    private readonly DispatcherTimer updateClock = new() { Interval = TimeSpan.FromHours(1) };
    private DateTimeOffset nextUpdateCheck;
    private WindowsRelease? availableUpdate;
    private string? stagedUpdate;
    private bool updating;

    private bool CanRestartForUpdate => !protection.IsPaused && protection.Statuses.All(item =>
        item.Phase is not (ProtectionPhase.Frozen or ProtectionPhase.FreezeFailed or ProtectionPhase.Closing or ProtectionPhase.Closed));

    private void InitializeUpdates()
    {
        SettingsPanel.CheckForUpdates += () => _ = CheckUpdateAsync();
        SettingsPanel.InstallUpdate += () => _ = InstallUpdateAsync();
        updateClock.Tick += (_, _) => _ = CheckUpdateAsync(automatic: true);
        ShowUpdateChannel();
    }

    private void StartUpdates()
    {
        if (!WindowsUpdates.IsConfigured || store.IsIsolated)
            return;

        updateClock.Start();
        _ = CheckUpdateAsync(automatic: true);
    }

    private void StopUpdates()
    {
        updateClock.Stop();
        updateLifetime.Cancel();
        updateLifetime.Dispose();
    }

    private void ShowUpdateChannel()
    {
        if (store.IsIsolated || !WindowsUpdates.IsConfigured)
            SettingsPanel.SetUpdateStatus("Канал обновлений Windows для этой сборки не настроен.", false, false);
        else if (settings.Updates == UpdateMode.Off)
            SettingsPanel.SetUpdateStatus("Автоматическая проверка выключена.", !updating, false);
        else
            SettingsPanel.SetUpdateStatus("Проверка обновлений доступна.", !updating, availableUpdate is not null && !updating);
    }

    private void TryAutoInstall()
    {
        if (settings.Updates == UpdateMode.Auto && availableUpdate is not null && CanRestartForUpdate && !updating)
            _ = InstallUpdateAsync();
    }

    private async Task CheckUpdateAsync(bool automatic = false)
    {
        if (store.IsIsolated || !WindowsUpdates.IsConfigured || updating
            || (automatic && (settings.Updates == UpdateMode.Off || DateTimeOffset.UtcNow < nextUpdateCheck)))
            return;

        updating = true;
        nextUpdateCheck = DateTimeOffset.UtcNow.AddDays(1);
        SettingsPanel.SetUpdateStatus("Проверяем обновления…", false, false);
        var token = updateLifetime.Token;
        try
        {
            availableUpdate = await WindowsUpdates.CheckAsync(token);
            token.ThrowIfCancellationRequested();
            string message = availableUpdate is { } update ? $"Доступна версия {update.Version}." : "Установлена актуальная версия.";
            SettingsPanel.SetUpdateStatus(message, true, availableUpdate is not null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsUpdateFailure(error))
        {
            SettingsPanel.SetUpdateStatus("Не удалось проверить подпись или получить обновление.", true, false);
        }
        finally
        {
            updating = false;
        }
        if (!token.IsCancellationRequested)
            TryAutoInstall();
    }

    private async Task InstallUpdateAsync()
    {
        if (updating || availableUpdate is not { } update || store.IsIsolated || !WindowsUpdates.IsConfigured)
            return;
        if (!CanRestartForUpdate)
        {
            SettingsPanel.SetUpdateStatus("Установка доступна, когда приложения не заморожены и защита вне паузы.", true, true);
            return;
        }

        updating = true;
        SettingsPanel.SetUpdateStatus("Загружаем и проверяем архив…", false, false);
        var token = updateLifetime.Token;
        try
        {
            stagedUpdate ??= await WindowsUpdates.StageAsync(update, token);
            token.ThrowIfCancellationRequested();
            if (!CanRestartForUpdate)
            {
                SettingsPanel.SetUpdateStatus("Архив проверен. Ожидаем завершения заморозки или паузы.", true, true);
                return;
            }
            WindowsUpdates.StartInstaller(stagedUpdate);
            ((App)Application.Current).Quit();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsUpdateFailure(error))
        {
            // Keep a manual retry available, without retrying an installation every UI tick.
            availableUpdate = null;
            stagedUpdate = null;
            SettingsPanel.SetUpdateStatus("Не удалось подготовить установку обновления.", true, false);
        }
        finally
        {
            updating = false;
        }
    }

    private static bool IsUpdateFailure(Exception error) =>
        error is HttpRequestException or IOException or UnauthorizedAccessException or JsonException
            or CryptographicException or FormatException or ArgumentException or InvalidOperationException
            or OperationCanceledException or System.ComponentModel.Win32Exception;
}
