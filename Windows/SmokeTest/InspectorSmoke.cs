using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;

internal static class InspectorSmoke
{
    private const uint CloseMessage = 0x0010;
    private const int ExtendedFrameBounds = 9;
    private const uint CopyLayeredWindows = 0x40cc0020; // SRCCOPY | CAPTUREBLT
    private static readonly TimeSpan UiTimeout = TimeSpan.FromSeconds(7);

    private static readonly (string Id, string Heading)[] Tabs =
    [
        ("OverviewTab", "Проверки"),
        ("AppsTab", "Защищаемые приложения"),
        ("AllowedTab", "Разрешённые адреса и страны"),
        ("NetworksTab", "Доверенные сети"),
        ("CheckTab", "Проверка на утечки"),
        ("JournalTab", "Статистика и журнал"),
        ("SettingsTab", "Заморозка и закрытие")
    ];

    internal static Task VerifyTabsAsync(nint panel) => OnAutomationThreadAsync(() =>
    {
        var window = AutomationElement.FromHandle(panel);
        foreach (var (id, heading) in Tabs)
        {
            SelectTab(window, id, heading);
            Console.WriteLine($"PASS {id} displays {heading}");
            if (id == "AppsTab")
                VerifyAppDiscovery(window);
        }
        SelectTab(window, Tabs[0].Id, Tabs[0].Heading);
    }, TimeSpan.FromSeconds(35));

    internal static Task HidePanelAsync(nint panel) => OnAutomationThreadAsync(() =>
    {
        if (!PostMessage(panel, CloseMessage, 0, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        WaitFor(() => IsWindowVisible(panel) ? null : "hidden", "inspector panel to hide");
    }, TimeSpan.FromSeconds(10));

    internal static async Task VerifyQuickMenuAsync(int processId, nint panel, string? screenshots)
    {
        var menuHandle = await Task.Run(() =>
        {
            var popup = WaitFor(() => FindQuickMenu(processId), "quick menu window");
            var menu = popup.Element;
            if (menu.Current.Name != "SafeNet — меню")
                throw new InvalidOperationException($"Unexpected quick menu window title: {menu.Current.Name}");

            var frozen = FindText(menu, "Приложения заморожены");
            WaitFor(() => frozen() is { } status && !status.Current.IsOffscreen ? status : null,
                "visible frozen status in quick menu");
            _ = FindButton(menu, "QuickOpenPanel");
            _ = FindButton(menu, "QuickPause");
            return popup.Handle;
        }).WaitAsync(TimeSpan.FromSeconds(20));

        await CaptureAsync(menuHandle, screenshots, "quick-menu-frozen.png", dark: true);
        await OnAutomationThreadAsync(() =>
        {
            var menu = AutomationElement.FromHandle(menuHandle);
            VerifyFrozenMenuActions(menu);
            FindButton(menu, "QuickOpenPanel").Invoke();
            WaitFor(() => IsWindowVisible(panel) ? "visible" : null, "inspector reopened by the quick menu button");
            WaitFor(() => IsWindowVisible(menuHandle) ? null : "hidden", "quick menu dismissed after opening inspector");
        }, TimeSpan.FromSeconds(25));
    }

    internal static async Task CaptureAsync(nint window, string? directory, string filename, bool dark)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        try
        {
            await Task.Run(() => Capture(window, directory, filename, dark, token)).WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Console.WriteLine($"SKIP {filename}: Windows screen capture timed out.");
        }
    }

    private static Task OnAutomationThreadAsync(Action action, TimeSpan timeout) =>
        // The caller and the runner's desktop never need keyboard focus. UI Automation runs on a worker MTA.
        Task.Run(action).WaitAsync(timeout);

    private static void SelectTab(AutomationElement window, string id, string heading)
    {
        var tabs = WaitFor(() => window.FindFirst(TreeScope.Descendants,
            Named(AutomationElement.AutomationIdProperty, "InspectorTabs")), "inspector tab strip");
        var tab = WaitFor(() => tabs.FindFirst(TreeScope.Descendants, new AndCondition(
            Named(AutomationElement.AutomationIdProperty, id),
            Named(AutomationElement.ControlTypeProperty, ControlType.TabItem))), id);
        if (!tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var item) || item is not SelectionItemPattern selection)
            throw new InvalidOperationException($"{id} does not expose SelectionItemPattern.");
        selection.Select();

        var text = FindText(window, heading);
        WaitFor(() => selection.Current.IsSelected && text() is { } child && !child.Current.IsOffscreen ? child : null,
            $"selected {id} with visible heading {heading}");
    }

    private static void VerifyAppDiscovery(AutomationElement panel)
    {
        var discovery = WaitFor(() => FindId(panel, "AppDiscovery"), "application discovery expander");
        if (!discovery.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var item) ||
            item is not ExpandCollapsePattern expander)
        {
            throw new InvalidOperationException("AppDiscovery does not expose ExpandCollapsePattern.");
        }

        expander.Expand();
        WaitFor(() => expander.Current.ExpandCollapseState == ExpandCollapseState.Expanded &&
                      FindId(panel, "DiscoveredApplications") is { } selector &&
                      selector.Current.ControlType == ControlType.ComboBox && !selector.Current.IsOffscreen
            ? selector : null, "visible discovered-app selector");
        expander.Collapse();
        Console.WriteLine("PASS application discovery expands and shows its selector");
    }

    private static void VerifyFrozenMenuActions(AutomationElement menu)
    {
        var previous = WaitFor(() => ReadCountdown(menu), "visible freeze countdown");
        // Wait for a fresh timer tick before extending so the baseline does not carry an old display value.
        var baseline = WaitFor(() => ReadCountdown(menu) is { } sample && sample.Remaining < previous.Remaining
            ? sample : null, "fresh freeze countdown tick");
        FindButton(menu, "QuickExtend").Invoke();
        var extended = WaitFor(() => ReadCountdown(menu) is { } sample && sample.Remaining > baseline.Remaining
            ? sample : null, "extended freeze countdown");
        double secondsAdded = (extended.Remaining - baseline.Remaining).TotalSeconds
            + Stopwatch.GetElapsedTime(baseline.ObservedAt, extended.ObservedAt).TotalSeconds;
        // The UI reports whole seconds while the monotonic timer keeps subsecond precision.
        if (Math.Abs(secondsAdded - 60) > 1.25)
            throw new InvalidOperationException($"Expected a 60-second extension. Observed {secondsAdded:F2} seconds.");
        Console.WriteLine("PASS quick menu extends the freeze countdown by one minute");

        const string closeId = "QuickCloseFrozen";
        const string initial = "Закрыть сейчас";
        var button = WaitFor(() => FindId(menu, closeId) is { } element && element.Current.Name == initial
            ? element : null, "initial close-button label");
        var confirmation = Stopwatch.StartNew();
        GetInvokePattern(button, closeId).Invoke();
        WaitFor(() => FindId(menu, closeId) is { } element && element.Current.Name == "Точно закрыть?"
            ? element : null, "close confirmation label after the first click");
        // Never invoke the button a second time. The fixture must stay alive and suspended.
        WaitFor(() => FindId(menu, closeId) is { } element && element.Current.Name == initial
            ? element : null, "close confirmation to expire");
        if (confirmation.Elapsed.TotalSeconds is < 3.8 or > 6)
            throw new InvalidOperationException($"Expected confirmation to expire after four seconds. Observed {confirmation.Elapsed.TotalSeconds:F2} seconds.");
        Console.WriteLine("PASS quick close requires a second click and its confirmation expires");
    }

    private static CountdownSample? ReadCountdown(AutomationElement menu)
    {
        var timer = FindId(menu, "QuickFreezeTimer");
        if (timer is null || timer.Current.IsOffscreen ||
            !TimeSpan.TryParseExact(timer.Current.Name, @"mm\:ss", CultureInfo.InvariantCulture, out var remaining))
            return null;
        return new CountdownSample(remaining, Stopwatch.GetTimestamp());
    }

    private sealed record CountdownSample(TimeSpan Remaining, long ObservedAt);

    private static QuickWindow? FindQuickMenu(int processId)
    {
        // The WPF tool window is hidden from the taskbar and need not be a desktop UIA tree child.
        var handles = new List<nint>();
        _ = EnumWindows((handle, context) =>
        {
            _ = GetWindowThreadProcessId(handle, out uint pid);
            if (pid == (uint)processId && IsWindowVisible(handle))
                handles.Add(handle);
            return true;
        }, nint.Zero);

        foreach (nint handle in handles)
        {
            var element = AutomationElement.FromHandle(handle);
            if (element.Current.AutomationId == "QuickMenu" || element.Current.Name == "SafeNet — меню")
                return new QuickWindow(handle, element);
        }
        return null;
    }

    private sealed record QuickWindow(nint Handle, AutomationElement Element);

    private static InvokePattern FindButton(AutomationElement window, string id)
    {
        var button = WaitFor(() => window.FindFirst(TreeScope.Descendants, new AndCondition(
            Named(AutomationElement.AutomationIdProperty, id),
            Named(AutomationElement.ControlTypeProperty, ControlType.Button))), id);
        return GetInvokePattern(button, id);
    }

    private static InvokePattern GetInvokePattern(AutomationElement button, string id)
    {
        if (!button.Current.IsEnabled || button.Current.IsOffscreen ||
            !button.TryGetCurrentPattern(InvokePattern.Pattern, out var item) || item is not InvokePattern invoke)
        {
            throw new InvalidOperationException($"{id} is not a visible, enabled button with InvokePattern.");
        }

        return invoke;
    }

    private static AutomationElement? FindId(AutomationElement window, string id) => window.FindFirst(
        TreeScope.Descendants, Named(AutomationElement.AutomationIdProperty, id));

    private static Func<AutomationElement?> FindText(AutomationElement window, string text)
    {
        var condition = new AndCondition(Named(AutomationElement.NameProperty, text),
            Named(AutomationElement.ControlTypeProperty, ControlType.Text));
        return () => window.FindFirst(TreeScope.Descendants, condition);
    }

    private static PropertyCondition Named(AutomationProperty property, object value) => new(property, value);

    private static T WaitFor<T>(Func<T?> find, string description) where T : class
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < UiTimeout)
        {
            try
            {
                if (find() is { } value)
                    return value;
            }
            catch (ElementNotAvailableException) { }
            Thread.Sleep(100);
        }
        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private static void Capture(nint window, string directory, string filename, bool dark, CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var timer = Stopwatch.StartNew();
            while (!token.IsCancellationRequested && timer.Elapsed < TimeSpan.FromSeconds(4))
            {
                if (GetForegroundWindow() != window)
                {
                    if (window != nint.Zero)
                        _ = SetForegroundWindow(window);
                }
                else
                {
                    using var bitmap = ReadWindowPixels(window);
                    if (bitmap is not null && !token.IsCancellationRequested && GetForegroundWindow() == window
                        && MatchesTheme(bitmap, dark))
                    {
                        bitmap.Save(Path.Combine(directory, filename), ImageFormat.Png);
                        Console.WriteLine($"Captured {filename} from the Windows desktop ({bitmap.Width}×{bitmap.Height})");
                        return;
                    }
                }
                Thread.Sleep(200);
            }
            if (!token.IsCancellationRequested)
                Console.WriteLine($"SKIP {filename}: the requested window or theme was not visible on the Windows desktop.");
        }
        catch (Exception error) when (error is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.WriteLine($"SKIP {filename}: {error.Message}");
        }
    }

    private static Bitmap? ReadWindowPixels(nint window)
    {
        // DWM reports physical coordinates, so request the same coordinate system for the screen copy.
        nint previous = SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        try
        {
            if (DwmGetWindowAttribute(window, ExtendedFrameBounds, out var rectangle, Marshal.SizeOf<NativeRectangle>()) < 0
                && !GetWindowRect(window, out rectangle))
            {
                return null;
            }

            int width = rectangle.Right - rectangle.Left;
            int height = rectangle.Bottom - rectangle.Top;
            if (width is < 64 or > 8192 || height is < 64 or > 8192)
                return null;

            _ = DwmFlush();
            var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            try
            {
                using var graphics = Graphics.FromImage(bitmap);
                CopyScreenRectangle(graphics, rectangle.Left, rectangle.Top, width, height);
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
        finally
        {
            if (previous != nint.Zero)
                _ = SetThreadDpiAwarenessContext(previous);
        }
    }

    private static void CopyScreenRectangle(Graphics graphics, int left, int top, int width, int height)
    {
        nint screen = GetDC(nint.Zero);
        if (screen == nint.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            nint target = graphics.GetHdc();
            try
            {
                if (!BitBlt(target, 0, 0, width, height, screen, left, top, CopyLayeredWindows))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                graphics.ReleaseHdc(target);
            }
        }
        finally
        {
            _ = ReleaseDC(nint.Zero, screen);
        }
    }

    private static bool MatchesTheme(Bitmap image, bool dark)
    {
        var colors = new HashSet<int>();
        long light = 0;
        int samples = 0;
        for (int y = 4; y < image.Height; y += 8)
        for (int x = 4; x < image.Width; x += 8)
        {
            Color color = image.GetPixel(x, y);
            colors.Add(color.ToArgb());
            light += (color.R * 2126 + color.G * 7152 + color.B * 722) / 10_000;
            samples++;
        }
        // Refuse blank/locked-desktop captures and label themes only when their pixels agree.
        return colors.Count >= 12 && (dark ? light < samples * 110L : light > samples * 150L);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle
    {
        internal int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint handle, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint handle);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindow(nint handle, nint context);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindow callback, nint context);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint handle);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint handle, out NativeRectangle rectangle);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source,
        int sourceX, int sourceY, uint operation);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out NativeRectangle rectangle, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
