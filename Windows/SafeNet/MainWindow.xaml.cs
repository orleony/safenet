using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;

namespace SafeNet;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 4096
    };

    private readonly CancellationTokenSource closing = new();

    public MainWindow()
    {
        InitializeComponent();
    }

    private async void CheckIp(object sender, RoutedEventArgs e)
    {
        var token = closing.Token;
        CheckButton.IsEnabled = false;
        IpValue.Text = "—";
        CountryValue.Text = "—";
        SetStatus("Проверяем IP…");
        try
        {
            var result = await NetworkProbe.CheckAsync(Http, token);
            token.ThrowIfCancellationRequested();
            IpValue.Text = result.Address.ToString();
            CountryValue.Text = result.Country ?? "Не определена";
            SetStatus("Проверка завершена.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The window has closed.
        }
        catch (OperationCanceledException)
        {
            SetStatus("Сервис не ответил вовремя. Повторите проверку.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or FormatException)
        {
            if (!token.IsCancellationRequested)
                SetStatus("Не удалось получить IP. Проверьте подключение и попробуйте ещё раз.");
        }
        finally
        {
            if (!token.IsCancellationRequested)
                CheckButton.IsEnabled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        closing.Cancel();
        closing.Dispose();
        base.OnClosed(e);
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
        var peer = UIElementAutomationPeer.CreatePeerForElement(StatusText);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
