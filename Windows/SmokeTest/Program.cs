using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SafeNet;

if (args is ["--heartbeat", string output])
{
    await WriteHeartbeatAsync(output);
    return 0;
}

if (args is ["--heartbeat-tree", string parentOutput, string worker, string workerOutput, string pidFile])
{
    using var descendant = Process.Start(Launch(worker, "--heartbeat", workerOutput))!;
    File.WriteAllText(pidFile, descendant.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    await WriteHeartbeatAsync(parentOutput);
    return 0;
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
string childExecutable = Path.Combine(fixtureDirectory, "SafeNet-Protection-Worker.exe");
string heartbeat = Path.Combine(temporary, "heartbeat");
string childHeartbeat = Path.Combine(temporary, "child-heartbeat");
string childPid = Path.Combine(temporary, "child-pid");
string config = Path.Combine(temporary, "config.json");
string pipe = CommandPipe.NameFor(temporary);
Process? target = null;
Process? child = null;
Process? app = null;
Task<string>? appErrors = null;
string? screenshots = Environment.GetEnvironmentVariable("SAFENET_SCREENSHOTS_DIR");

try
{
    Console.WriteLine("Starting the disposable fixture");
    // The parent has the same EXE name as the runner, but only its full path is protected.
    Directory.CreateDirectory(fixtureDirectory);
    foreach (var name in new[] { "SmokeTest.dll", "SmokeTest.deps.json", "SmokeTest.runtimeconfig.json" })
        File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(fixtureDirectory, name));
    File.Copy(fixture, fixtureExecutable);
    File.Copy(fixture, childExecutable);
    SetRules("NL", protectFixture: false);
    target = Process.Start(Launch(fixtureExecutable, "--heartbeat-tree", heartbeat, childExecutable, childHeartbeat, childPid))!;
    await UntilAsync(() => Length(heartbeat) > 2 && Length(childHeartbeat) > 2, "both fixture heartbeats");
    child = Process.GetProcessById(int.Parse(File.ReadAllText(childPid), System.Globalization.CultureInfo.InvariantCulture));

    Console.WriteLine("Starting SafeNet with isolated rules");
    var info = Launch(executable, "--background");
    info.Environment["SAFENET_CONFIG_DIR"] = temporary;
    info.Environment["SAFENET_FAKE_IP"] = "203.0.113.21,GB";
    info.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
    info.RedirectStandardError = true;
    app = Process.Start(info)!;
    appErrors = app.StandardError.ReadToEndAsync();

    await WaitForGuardStatusAsync("Нет защищаемых приложений");
    await ConfirmBothResumedAsync("unconfigured application processes to keep running before selection");
    var opened = await SendAsync("panel");
    if (opened.Code != 0)
        throw new InvalidOperationException(await DescribeAppFailureAsync(opened.Text));
    await UntilAsync(() =>
    {
        app.Refresh();
        return !app.HasExited && app.MainWindowHandle != IntPtr.Zero;
    }, "visible SafeNet panel");
    Console.WriteLine("PASS opens the SafeNet panel through its normal CLI command");

    nint panel = app.MainWindowHandle;
    await InspectorSmoke.AddRunningApplicationAsync(panel, fixtureExecutable, screenshots);
    await UntilAsync(RuleIsEnabled, "enabled fixture rule persisted after adding it from Windows processes");
    Console.WriteLine("PASS adding a live process through the panel saves and enables its exact executable");
    await WaitForFrozenAsync();
    await ConfirmStoppedAsync();
    Console.WriteLine("PASS freezes the selected fixture and its child process on a disallowed IP");

    await InspectorSmoke.VerifyTabsAsync(panel);
    Console.WriteLine("PASS all seven inspector tabs select and display their actual content");
    await InspectorSmoke.CaptureAsync(panel, screenshots, "panel-dark.png", dark: true);
    await InspectorSmoke.VerifyDarkSettingsAsync(panel, screenshots);
    await InspectorSmoke.VerifyPointerControlsAsync(panel, screenshots);

    await InspectorSmoke.HidePanelAsync(panel);
    var menu = await SendAsync("menu");
    if (menu.Code != 0)
        throw new InvalidOperationException(menu.Text);
    long frozenHeartbeat = Length(heartbeat);
    await InspectorSmoke.VerifyQuickMenuAsync(app.Id, panel, screenshots);
    Console.WriteLine("PASS opens the frozen quick menu and reopens the inspector from it");
    if (Length(heartbeat) != frozenHeartbeat)
        throw new InvalidOperationException("The fixture wrote a heartbeat during the frozen-menu actions.");
    await ConfirmStoppedAsync();
    Console.WriteLine("PASS the fixture stays alive and suspended without confirming close");

    SetRules("NL", theme: "light");
    await InspectorSmoke.VerifyLightSettingsAsync(panel);
    await InspectorSmoke.CaptureAsync(panel, screenshots, "panel-light.png", dark: false);

    var allowed = await SendAsync("allow", "GB");
    if (allowed.Code != 0)
        throw new InvalidOperationException(allowed.Text);
    await ConfirmBothResumedAsync("resume after allow");
    Console.WriteLine("PASS CLI allow releases the fixture and its child");

    SetRules("NL");
    await WaitForFrozenAsync();
    await ConfirmStoppedAsync();
    Console.WriteLine("PASS config file reload reapplies protection");

    long prior = Length(heartbeat);
    long priorChild = Length(childHeartbeat);
    app.Kill(entireProcessTree: false);
    await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    await UntilAsync(() => Length(heartbeat) > prior + 2 && Length(childHeartbeat) > priorChild + 2,
        "watchdog resumes both processes after crash");
    Console.WriteLine("PASS watchdog resumes both processes after SafeNet exits abruptly");

    app.Dispose();
    app = null;
    SetRules("NL", timeout: "Close", graceSeconds: 3, closeTimeoutSeconds: 8);
    app = Process.Start(info)!;
    appErrors = app.StandardError.ReadToEndAsync();
    await WaitForGuardStatusAsync("Закрываем приложения");
    var recovered = await SendAsync("allow", "GB");
    if (recovered.Code != 0)
        throw new InvalidOperationException(recovered.Text);
    await Task.Delay(TimeSpan.FromSeconds(9));
    await ConfirmBothResumedAsync("restored route cancels pending forced closure of both processes");
    Console.WriteLine("PASS an allowed route cancels pending forced closure");

    SetRules("NL", timeout: "Close", graceSeconds: 3);
    await Task.WhenAll(target.WaitForExitAsync(), child.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(25));
    var status = await SendAsync("status");
    if (status.Code != 0)
        throw new InvalidOperationException(status.Text);
    Console.WriteLine("PASS a configured timeout closes the actual fixture and its child process");
    return 0;
}
finally
{
    KillIfRunning(app);
    KillIfRunning(target, entireTree: true);
    KillIfRunning(child);
    try { Directory.Delete(temporary, recursive: true); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
}

void SetRules(string allowed, string theme = "dark", bool protectFixture = true,
    string timeout = "KeepFrozen", int graceSeconds = 600, int closeTimeoutSeconds = 1)
{
    var contents = JsonSerializer.Serialize(new
    {
        apps = protectFixture ? new[] { new { path = fixtureExecutable, name = "SafeNet test fixture", enabled = true } } : [],
        allowed,
        theme,
        onTimeout = timeout,
        graceSeconds,
        closeTimeoutSeconds
    });
    string pending = config + ".tmp";
    File.WriteAllText(pending, contents);
    File.Move(pending, config, overwrite: true);
}

bool RuleIsEnabled()
{
    using var document = JsonDocument.Parse(File.ReadAllText(config));
    return document.RootElement.GetProperty("apps").EnumerateArray().Any(rule =>
        string.Equals(rule.GetProperty("path").GetString(), fixtureExecutable, StringComparison.OrdinalIgnoreCase)
        && rule.GetProperty("enabled").GetBoolean());
}

static long Length(string file) => File.Exists(file) ? new FileInfo(file).Length : 0;

static async Task WriteHeartbeatAsync(string file)
{
    while (true)
    {
        File.AppendAllText(file, ".");
        await Task.Delay(150);
    }
}

Task WaitForFrozenAsync() => WaitForGuardStatusAsync("Приложения заморожены");

async Task WaitForGuardStatusAsync(string expected)
{
    var timer = Stopwatch.StartNew();
    CommandReply? lastReply = null;
    while (timer.Elapsed < TimeSpan.FromSeconds(20))
    {
        var reply = await SendAsync("status");
        lastReply = reply;
        if (reply.Code == 0 && reply.Text.Contains(expected, StringComparison.Ordinal))
            return;
        if (app?.HasExited == true)
            throw new InvalidOperationException(await DescribeAppFailureAsync($"SafeNet did not report '{expected}'."));
        await Task.Delay(200);
    }
    throw new TimeoutException($"SafeNet did not report '{expected}' for the fixture. {lastReply?.Text}");
}

async Task<string> DescribeAppFailureAsync(string message)
{
    if (app?.HasExited != true)
        return message;
    string details = appErrors is null ? "" : await appErrors.WaitAsync(TimeSpan.FromSeconds(3));
    return $"{message} SafeNet exited with 0x{app.ExitCode:X8}. {details}";
}

Task<CommandReply> SendAsync(params string[] command) =>
    CommandPipe.SendAsync(pipe, command).WaitAsync(TimeSpan.FromSeconds(6));

async Task ConfirmStoppedAsync()
{
    await Task.Delay(250);
    long before = Length(heartbeat);
    long beforeChild = Length(childHeartbeat);
    await Task.Delay(900);
    if (target?.HasExited != false || child?.HasExited != false ||
        Length(heartbeat) != before || Length(childHeartbeat) != beforeChild)
        throw new InvalidOperationException("Both fixture processes must be alive and their heartbeats must stop.");
}

async Task ConfirmBothResumedAsync(string description)
{
    long prior = Length(heartbeat);
    long priorChild = Length(childHeartbeat);
    await UntilAsync(() => Length(heartbeat) > prior + 2 && Length(childHeartbeat) > priorChild + 2, description);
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

static void KillIfRunning(Process? process, bool entireTree = false)
{
    if (process is null)
        return;
    using (process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: entireTree);
            process.WaitForExit(5000);
        }
    }
}
