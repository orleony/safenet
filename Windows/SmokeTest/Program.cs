using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SafeNet;

if (args is ["--heartbeat", string output])
{
    while (true)
    {
        File.AppendAllText(output, ".");
        await Task.Delay(150);
    }
}

if (!OperatingSystem.IsWindows() || args is not [string folder] || Environment.ProcessPath is not { } fixture)
{
    Console.Error.WriteLine("Run on Windows with the path to an extracted SafeNet build.");
    return 2;
}

string executable = Path.Combine(Path.GetFullPath(folder), "SafeNet.exe");
if (!File.Exists(executable) || !Path.GetFileName(fixture).Equals("SmokeTest.exe", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("SafeNet.exe or the SmokeTest apphost is missing.");
    return 2;
}

string temporary = Directory.CreateTempSubdirectory("SafeNet-smoke-").FullName;
string fixtureDirectory = Path.Combine(temporary, "fixture");
string fixtureExecutable = Path.Combine(fixtureDirectory, Path.GetFileName(fixture));
string heartbeat = Path.Combine(temporary, "heartbeat");
string config = Path.Combine(temporary, "config.json");
string pipe = CommandPipe.NameFor(temporary);
Process? target = null;
Process? app = null;
Task<string>? appErrors = null;
string? screenshots = Environment.GetEnvironmentVariable("SAFENET_SCREENSHOTS_DIR");

try
{
    Console.WriteLine("Starting the disposable fixture");
    // SafeNet matches the executable path. Protect a copy so the test runner stays outside the rule.
    Directory.CreateDirectory(fixtureDirectory);
    foreach (var name in new[] { "SmokeTest.exe", "SmokeTest.dll", "SmokeTest.deps.json", "SmokeTest.runtimeconfig.json" })
        File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(fixtureDirectory, name));
    SetRules("NL");
    target = Process.Start(Launch(fixtureExecutable, "--heartbeat", heartbeat))!;
    await UntilAsync(() => Length() > 2, "fixture heartbeat");

    Console.WriteLine("Starting SafeNet with isolated rules");
    var info = Launch(executable, "--background");
    info.Environment["SAFENET_CONFIG_DIR"] = temporary;
    info.Environment["SAFENET_FAKE_IP"] = "203.0.113.21,GB";
    info.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
    info.RedirectStandardError = true;
    app = Process.Start(info)!;
    appErrors = app.StandardError.ReadToEndAsync();

    Console.WriteLine("Waiting for the fixture to freeze");
    await WaitForFrozenAsync();
    await ConfirmStoppedAsync();
    Console.WriteLine("PASS freezes exactly the selected fixture on a disallowed IP");

    var opened = await SendAsync("panel");
    if (opened.Code != 0)
        throw new InvalidOperationException(opened.Text);
    await UntilAsync(() =>
    {
        app.Refresh();
        return !app.HasExited && app.MainWindowHandle != IntPtr.Zero;
    }, "visible SafeNet panel");
    Console.WriteLine("PASS opens the SafeNet panel through its normal CLI command");

    nint panel = app.MainWindowHandle;
    await InspectorSmoke.VerifyTabsAsync(panel);
    Console.WriteLine("PASS all seven inspector tabs select and display their actual content");
    await InspectorSmoke.CaptureAsync(panel, screenshots, "panel-dark.png", dark: true);
    await InspectorSmoke.VerifyDarkSettingsAsync(panel, screenshots);
    await InspectorSmoke.VerifyPointerControlsAsync(panel, screenshots);

    await InspectorSmoke.HidePanelAsync(panel);
    var menu = await SendAsync("menu");
    if (menu.Code != 0)
        throw new InvalidOperationException(menu.Text);
    long frozenHeartbeat = Length();
    await InspectorSmoke.VerifyQuickMenuAsync(app.Id, panel, screenshots);
    Console.WriteLine("PASS opens the frozen quick menu and reopens the inspector from it");
    if (Length() != frozenHeartbeat)
        throw new InvalidOperationException("The fixture wrote a heartbeat during the frozen-menu actions.");
    await ConfirmStoppedAsync();
    Console.WriteLine("PASS the fixture stays alive and suspended without confirming close");

    SetRules("NL", theme: "light");
    await InspectorSmoke.VerifyLightSettingsAsync(panel);
    await InspectorSmoke.CaptureAsync(panel, screenshots, "panel-light.png", dark: false);

    var allowed = await SendAsync("allow", "GB");
    if (allowed.Code != 0)
        throw new InvalidOperationException(allowed.Text);
    long prior = Length();
    await UntilAsync(() => Length() > prior + 2, "resume after allow");
    Console.WriteLine("PASS CLI allow releases the fixture");

    SetRules("NL");
    await WaitForFrozenAsync();
    await ConfirmStoppedAsync();
    Console.WriteLine("PASS config file reload reapplies protection");

    prior = Length();
    app.Kill(entireProcessTree: false);
    await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    await UntilAsync(() => Length() > prior + 2, "watchdog resume after crash");
    Console.WriteLine("PASS watchdog resumes the fixture after SafeNet exits abruptly");
    return 0;
}
finally
{
    KillIfRunning(app);
    KillIfRunning(target);
    try { Directory.Delete(temporary, recursive: true); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
}

void SetRules(string allowed, string theme = "dark")
{
    var contents = JsonSerializer.Serialize(new
    {
        apps = new[] { new { path = fixtureExecutable, name = "SafeNet test fixture", enabled = true } },
        allowed,
        theme,
        onTimeout = "KeepFrozen",
        graceSeconds = 600
    });
    string pending = config + ".tmp";
    File.WriteAllText(pending, contents);
    File.Move(pending, config, overwrite: true);
}

long Length() => File.Exists(heartbeat) ? new FileInfo(heartbeat).Length : 0;

async Task WaitForFrozenAsync()
{
    var timer = Stopwatch.StartNew();
    CommandReply? lastReply = null;
    while (timer.Elapsed < TimeSpan.FromSeconds(20))
    {
        var reply = await SendAsync("status");
        lastReply = reply;
        if (reply.Code == 0 && reply.Text.Contains("Приложения заморожены", StringComparison.Ordinal))
            return;
        if (app?.HasExited == true)
        {
            string details = appErrors is null ? "" : await appErrors.WaitAsync(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException($"SafeNet exited before reporting protection (0x{app.ExitCode:X8}). {details}");
        }
        await Task.Delay(200);
    }
    throw new TimeoutException($"SafeNet did not report a freeze for the fixture. {lastReply?.Text}");
}

Task<CommandReply> SendAsync(params string[] command) =>
    CommandPipe.SendAsync(pipe, command).WaitAsync(TimeSpan.FromSeconds(6));

async Task ConfirmStoppedAsync()
{
    await Task.Delay(250);
    long before = Length();
    await Task.Delay(900);
    if (target?.HasExited != false || Length() != before)
        throw new InvalidOperationException("The fixture must be alive and its heartbeat must stop.");
}

static async Task UntilAsync(Func<bool> condition, string description)
{
    var timer = Stopwatch.StartNew();
    while (timer.Elapsed < TimeSpan.FromSeconds(15))
    {
        if (condition())
            return;
        await Task.Delay(100);
    }
    throw new TimeoutException(description);
}

static ProcessStartInfo Launch(string path, params string[] parameters)
{
    var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
    foreach (string parameter in parameters)
        start.ArgumentList.Add(parameter);
    return start;
}

static void KillIfRunning(Process? process)
{
    if (process is null)
        return;
    using (process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: false);
            process.WaitForExit(5000);
        }
    }
}
