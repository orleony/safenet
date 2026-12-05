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
    private const ushort EscapeKey = 0x1b;
    private const ushort EndKey = 0x23;
    private const ushort AKey = 0x41;
    private const ushort VKey = 0x56;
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
        }
        SelectTab(window, Tabs[0].Id, Tabs[0].Heading);
    }, TimeSpan.FromSeconds(35));

    internal static Task HidePanelAsync(nint panel) => OnAutomationThreadAsync(() =>
    {
        if (!PostMessage(panel, CloseMessage, 0, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        WaitFor(() => IsWindowVisible(panel) ? null : "hidden", "inspector panel to hide");
    }, TimeSpan.FromSeconds(10));

    internal static async Task VerifyDarkSettingsAsync(nint panel, string? screenshots)
    {
        await OnAutomationThreadAsync(() =>
        {
            var window = AutomationElement.FromHandle(panel);
            SelectTab(window, "SettingsTab", "Настройки");
            SelectTab(window, "ProtectionSettingsSection", "Заморозка и закрытие", "SettingsSections");
            VerifySettingsFit(window, "Protection");
            FocusPanel(panel);
            VerifyGraceSeconds(panel, window);
        }, TimeSpan.FromSeconds(20));
        await CaptureAsync(panel, screenshots, "settings-protection-dark.png", dark: true);

        await VerifyPickerAsync(panel, "TimeoutActionPicker", "Держать замороженными", "Разморозить",
            ["Закрыть приложения", "Держать замороженными", "Разморозить"], screenshots);

        await OnAutomationThreadAsync(() =>
        {
            var window = AutomationElement.FromHandle(panel);
            SelectTab(window, "SystemSettingsSection", "Обновления", "SettingsSections");
        }, TimeSpan.FromSeconds(15));
        await CaptureAsync(panel, screenshots, "settings-system-dark.png", dark: true);
        await OnAutomationThreadAsync(() =>
            VerifySettingsFit(AutomationElement.FromHandle(panel), "System"), TimeSpan.FromSeconds(10));
        await RestoreOverviewAsync(panel);
    }

    internal static Task VerifyPointerControlsAsync(nint panel, string? screenshots) => OnAutomationThreadAsync(() =>
    {
        FocusPanel(panel);
        var window = AutomationElement.FromHandle(panel);
        VerifyFixedWindowSizes(panel, window);
        SelectTab(window, "AllowedTab", "Разрешённые адреса и страны");
        var picker = FindPicker(panel, "CountryPicker");
        picker.SetFocus();
        WaitFor(() => picker.Current.HasKeyboardFocus ? picker : null, "closed country picker to receive focus");
        var (x, y) = Center(picker);
        NativeInput.ScrollDown(panel, x, y);
        Thread.Sleep(250);
        if (!HasNoCountrySelection(picker))
            throw new InvalidOperationException("Scrolling selected a country or opened the closed country picker.");

        OpenPicker(panel, picker);
        var choice = WaitFor(() => VisibleChoices(picker).FirstOrDefault(option =>
            option.Current.Name.EndsWith(" · AU", StringComparison.Ordinal)), "visible Australia country option");
        if (!string.IsNullOrWhiteSpace(screenshots))
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Capture(panel, screenshots, "settings-country-dark.png", dark: true, activate: false,
                darkPopup: null, deadline.Token);
        }
        Click(panel, choice);
        WaitFor(() => IsSelected(picker, " · AU") ? picker : null, "Australia selected by pointer");
        WaitFor(() => !IsPickerOpen(picker) ? picker : null, "country picker to close after pointer selection");
        var add = WaitFor(() => FindId(window, "CountryAdd"), "add country button");
        Click(panel, add);
        var added = new AndCondition(Named(AutomationElement.NameProperty, "Убрать Австралия"),
            Named(AutomationElement.ControlTypeProperty, ControlType.Button));
        WaitFor(() => window.FindFirst(TreeScope.Descendants, added) is { } item && !item.Current.IsOffscreen
            && FindId(window, "CountryPicker") is { } updated && HasNoCountrySelection(updated)
            ? item : null, "Australia added and country picker reset");
        Console.WriteLine("PASS the closed country picker ignores the wheel, and pointer input adds Australia and resets the selection");
        SelectTab(window, Tabs[0].Id, Tabs[0].Heading);
    }, TimeSpan.FromSeconds(55));

    internal static async Task VerifyLightSettingsAsync(nint panel)
    {
        await OnAutomationThreadAsync(() =>
        {
            var window = AutomationElement.FromHandle(panel);
            SelectTab(window, "SettingsTab", "Настройки");
            SelectTab(window, "AppearanceSettingsSection", "Акцентный цвет", "SettingsSections");
        }, TimeSpan.FromSeconds(20));
        await VerifyPickerAsync(panel, "ThemePicker", "Светлая", "Тёмная", ["Системная", "Светлая", "Тёмная"]);
        await RestoreOverviewAsync(panel);
    }

    private static Task RestoreOverviewAsync(nint panel) => OnAutomationThreadAsync(() =>
        SelectTab(AutomationElement.FromHandle(panel), Tabs[0].Id, Tabs[0].Heading), TimeSpan.FromSeconds(10));

    private static void VerifySettingsFit(AutomationElement window, string section)
    {
        var viewport = WaitFor(() => FindId(window, "SectionScroll"), "settings scroll viewport");
        var save = WaitFor(() => FindId(window, "SettingsSave"), "settings save button");
        if (viewport.TryGetCurrentPattern(ScrollPattern.Pattern, out var scroll) && scroll is ScrollPattern pattern)
            Console.WriteLine($"{section} settings viewport shows {pattern.Current.VerticalViewSize:F1}% of content.");
        WaitFor(() => !save.Current.IsOffscreen &&
                      (!viewport.TryGetCurrentPattern(ScrollPattern.Pattern, out var item) ||
                       item is ScrollPattern { Current.VerticallyScrollable: false })
            ? save : null, $"{section} settings to fit at the default window size without vertical scrolling");
        Console.WriteLine($"PASS {section} settings fit at the default window size");
    }

    private static void VerifyFixedWindowSizes(nint panel, AutomationElement window)
    {
        var maximize = WaitFor(() => FindId(window, "MaximizePanel"), "maximize panel button");
        var normalSize = WindowSize(panel);
        Click(panel, maximize);
        WaitFor(() => IsZoomed(panel) && WindowSize(panel) != normalSize ? maximize : null, "panel to maximize by pointer");
        Click(panel, maximize);
        WaitFor(() => !IsZoomed(panel) && WindowSize(panel) == normalSize ? maximize : null,
            "panel to restore its default size by pointer");

        if (DwmGetWindowAttribute(panel, ExtendedFrameBounds, out var bounds, Marshal.SizeOf<NativeRectangle>()) < 0)
            throw new InvalidOperationException("Could not find the visible edge of the SafeNet panel.");
        NativeInput.Drag(panel, bounds.Right - 2, (bounds.Top + bounds.Bottom) / 2, bounds.Right - 60);
        Thread.Sleep(250);
        if (WindowSize(panel) != normalSize)
            throw new InvalidOperationException("Dragging the SafeNet window border changed its size.");
        Console.WriteLine("PASS the caption button maximizes and restores the panel, and dragging its border preserves its size");
    }

    private static Size WindowSize(nint window)
    {
        if (!GetWindowRect(window, out var bounds))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return new Size(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
    }

    private static void VerifyGraceSeconds(nint panel, AutomationElement window)
    {
        var field = WaitFor(() => FindId(window, "GraceSecondsInput"), "grace-seconds input");
        var value = (ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern);
        string original = value.Current.Value;
        Click(panel, field);
        WaitFor(() => field.Current.HasKeyboardFocus ? field : null, "grace-seconds input to receive pointer focus");
        NativeInput.PressControl(AKey);
        NativeInput.Type("Ab42");
        WaitFor(() => value.Current.Value == "42" ? field : null, "typed digits with letters ignored");
        Console.WriteLine("PASS grace-seconds input accepts typed digits and ignores typed letters");

        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
        {
            // Use the shared clipboard only on the disposable CI desktop.
            RunClipboardTest(value, field);
            Console.WriteLine("PASS grace-seconds input rejects a mixed-content clipboard paste");
        }

        NativeInput.PressControl(AKey);
        NativeInput.Type(original);
        WaitFor(() => value.Current.Value == original ? field : null, "original grace-seconds value to be restored");
    }

    private static void RunClipboardTest(ValuePattern value, AutomationElement field)
    {
        var result = new TaskCompletionSource();
        var clipboard = new Thread(() =>
        {
            try
            {
                System.Windows.Forms.Clipboard.SetText("A1B");
                result.SetResult();
            }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true };
        clipboard.SetApartmentState(ApartmentState.STA);
        clipboard.Start();
        result.Task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();

        NativeInput.PressControl(AKey);
        NativeInput.PressControl(VKey);
        NativeInput.Press(EndKey);
        NativeInput.Type("7");
        WaitFor(() => value.Current.Value == "427" ? field : null, "typed marker after rejecting invalid paste");
    }

    private static bool HasNoCountrySelection(AutomationElement picker) => !IsPickerOpen(picker)
        && !((SelectionPattern)picker.GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection()
            .Any(item => item.Current.Name.Contains(" · ", StringComparison.Ordinal));

    private static async Task VerifyPickerAsync(nint panel, string id, string original, string alternative,
        string[] labels, string? screenshots = null)
    {
        Rectangle? menuBounds = await Task.Run(() =>
        {
            var picker = FindPicker(panel, id);
            WaitFor(() => IsSelected(picker, original) ? picker : null, $"{id} loaded value {original}");
            FocusPanel(panel);
            OpenPicker(panel, picker);
            WaitFor(() => labels.All(label => FindVisibleChoice(picker, label) is not null) ? picker : null,
                $"{id} visible choices");
            var bounds = System.Windows.Rect.Empty;
            foreach (string label in labels)
            {
                if (FindVisibleChoice(picker, label) is not { } choice)
                    return (Rectangle?)null;
                bounds.Union(choice.Current.BoundingRectangle);
            }
            return bounds.IsEmpty ? (Rectangle?)null : Rectangle.FromLTRB(
                (int)Math.Ceiling(bounds.Left), (int)Math.Ceiling(bounds.Top),
                (int)Math.Floor(bounds.Right), (int)Math.Floor(bounds.Bottom));
        }).WaitAsync(TimeSpan.FromSeconds(20));

        await CaptureAsync(panel, screenshots, "settings-dropdown-dark.png", dark: true, activate: false, darkPopup: menuBounds);
        await OnAutomationThreadAsync(() =>
        {
            var picker = FindPicker(panel, id);
            // Screen capture is optional and must not affect the required item-selection checks.
            OpenPicker(panel, picker);
            ClickChoice(panel, picker, alternative);
            OpenPicker(panel, picker);
            ClickChoice(panel, picker, original);
            Console.WriteLine($"PASS a pointer click opens {id}, selects {alternative}, and restores {original}");
        }, TimeSpan.FromSeconds(25));
    }

    private static AutomationElement FindPicker(nint panel, string id)
    {
        var window = AutomationElement.FromHandle(panel);
        return WaitFor(() => FindId(window, id) is { } picker && picker.Current.ControlType == ControlType.ComboBox
            && picker.Current.IsEnabled && !picker.Current.IsOffscreen ? picker : null, $"visible {id} combo box");
    }

    private static void OpenPicker(nint panel, AutomationElement picker)
    {
        if (!IsPickerOpen(picker))
            Click(panel, picker);
        WaitFor(() => IsPickerOpen(picker) ? picker : null, $"{picker.Current.AutomationId} to open by pointer");
    }

    private static bool IsPickerOpen(AutomationElement picker) =>
        ((ExpandCollapsePattern)picker.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Current.ExpandCollapseState
        == ExpandCollapseState.Expanded;

    private static IEnumerable<AutomationElement> VisibleChoices(AutomationElement picker)
    {
        var options = picker.FindAll(TreeScope.Descendants, Named(AutomationElement.ControlTypeProperty, ControlType.ListItem));
        return options.Cast<AutomationElement>().Where(option => option.Current.IsEnabled && !option.Current.IsOffscreen);
    }

    private static AutomationElement? FindVisibleChoice(AutomationElement picker, string label) =>
        VisibleChoices(picker).FirstOrDefault(option => MatchesLabel(option, label));

    private static bool IsSelected(AutomationElement picker, string label) =>
        ((SelectionPattern)picker.GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection()
        .Any(item => MatchesLabel(item, label));

    private static bool MatchesLabel(AutomationElement item, string label) =>
        item.Current.Name.Contains(label, StringComparison.Ordinal);

    private static void ClickChoice(nint panel, AutomationElement picker, string label)
    {
        var choice = WaitFor(() => FindVisibleChoice(picker, label), $"visible dropdown choice {label}");
        Click(panel, choice);
        WaitFor(() => IsSelected(picker, label) ? picker : null, $"selected dropdown choice {label}");
        if (IsPickerOpen(picker))
            NativeInput.Press(EscapeKey);
        WaitFor(() => !IsPickerOpen(picker) ? picker : null, "dropdown to close after pointer selection");
    }

    private static void FocusPanel(nint panel)
    {
        _ = SetForegroundWindow(panel);
        WaitFor(() => GetForegroundWindow() == panel ? "focused" : null, "SafeNet to receive desktop input");
    }

    private static void Click(nint panel, AutomationElement element)
    {
        var (x, y) = Center(element);
        NativeInput.Click(panel, x, y);
    }

    private static (int X, int Y) Center(AutomationElement element)
    {
        var bounds = element.Current.BoundingRectangle;
        if (element.Current.IsOffscreen || bounds.IsEmpty)
            throw new InvalidOperationException($"The SafeNet input target {element.Current.AutomationId} has no visible area.");
        return ((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
    }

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

    internal static async Task CaptureAsync(nint window, string? directory, string filename, bool dark,
        bool activate = true, Rectangle? darkPopup = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        try
        {
            await Task.Run(() => Capture(window, directory, filename, dark, activate, darkPopup, token)).WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Console.WriteLine($"SKIP {filename}: Windows screen capture timed out.");
        }
    }

    private static Task OnAutomationThreadAsync(Action action, TimeSpan timeout) =>
        // Keep UI Automation on a worker MTA while the app receives input on its own UI thread.
        Task.Run(action).WaitAsync(timeout);

    private static void SelectTab(AutomationElement window, string id, string heading, string tabsId = "InspectorTabs")
    {
        var tabs = WaitFor(() => window.FindFirst(TreeScope.Descendants,
            Named(AutomationElement.AutomationIdProperty, tabsId)), tabsId);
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

    internal static Task AddRunningApplicationAsync(nint panel, string executable, string? screenshots) =>
        OnAutomationThreadAsync(() =>
    {
        FocusPanel(panel);
        var window = AutomationElement.FromHandle(panel);
        SelectTab(window, "AppsTab", "Защищаемые приложения");
        Click(panel, WaitFor(() => FindId(window, "AddProtectedApplication"), "add protected application button"));
        var search = WaitFor(() => FindId(window, "RunningAppSearch"), "running application search field");
        Click(panel, search);
        WaitFor(() => search.Current.HasKeyboardFocus ? search : null, "application search to receive pointer focus");
        NativeInput.PressControl(AKey);
        NativeInput.Type(executable);
        var typedSearch = (ValuePattern)search.GetCurrentPattern(ValuePattern.Pattern);
        WaitFor(() => string.Equals(typedSearch.Current.Value, executable, StringComparison.OrdinalIgnoreCase)
            ? search : null, "the running-process search to receive the full path");

        var results = WaitFor(() => FindId(window, "RunningAppResults"), "running applications result list");
        var rowTypes = new OrCondition(Named(AutomationElement.ControlTypeProperty, ControlType.ListItem),
            Named(AutomationElement.ControlTypeProperty, ControlType.DataItem));
        var row = WaitFor(() => results.FindAll(TreeScope.Descendants, rowTypes).Cast<AutomationElement>()
            .FirstOrDefault(candidate => !candidate.Current.IsOffscreen &&
                candidate.Current.Name.Contains(executable, StringComparison.OrdinalIgnoreCase)),
            "disposable fixture found by searching the running application list");
        Click(panel, row);
        var selected = (SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern);
        WaitFor(() => selected.Current.IsSelected ? row : null, "the matching process to be selected by pointer");
        if (!string.IsNullOrWhiteSpace(screenshots))
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Capture(panel, screenshots, "running-app-picker-dark.png", dark: true, activate: false,
                darkPopup: null, deadline.Token);
        }

        var add = WaitFor(() => FindId(window, "RunningAppAdd") is { } button && button.Current.IsEnabled
            && !button.Current.IsOffscreen ? button : null, "selected application ready to protect");
        Click(panel, add);
        WaitFor(() => FindId(window, "AddProtectedApplication") is { } reopened
            && !reopened.Current.IsOffscreen ? reopened : null, "application added and running-process list dismissed");
        SelectTab(window, Tabs[0].Id, Tabs[0].Heading);
    }, TimeSpan.FromSeconds(35));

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

    private static void Capture(nint window, string directory, string filename, bool dark, bool activate,
        Rectangle? darkPopup, CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var timer = Stopwatch.StartNew();
            while (!token.IsCancellationRequested && timer.Elapsed < TimeSpan.FromSeconds(4))
            {
                if (GetForegroundWindow() != window)
                {
                    if (activate && window != nint.Zero)
                        _ = SetForegroundWindow(window);
                }
                else
                {
                    using var bitmap = ReadWindowPixels(window, out var windowBounds);
                    if (bitmap is not null && !token.IsCancellationRequested && GetForegroundWindow() == window
                        && MatchesTheme(bitmap, dark))
                    {
                        bitmap.Save(Path.Combine(directory, filename), ImageFormat.Png);
                        Console.WriteLine($"Captured {filename} from the Windows desktop ({bitmap.Width}×{bitmap.Height})");
                        if (darkPopup is { } popup)
                            VerifyDarkPopup(bitmap, windowBounds, popup);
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

    private static Bitmap? ReadWindowPixels(nint window, out NativeRectangle rectangle)
    {
        // DWM reports physical coordinates, so request the same coordinate system for the screen copy.
        nint previous = SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        try
        {
            if (DwmGetWindowAttribute(window, ExtendedFrameBounds, out rectangle, Marshal.SizeOf<NativeRectangle>()) < 0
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

    private static void VerifyDarkPopup(Bitmap bitmap, NativeRectangle window, Rectangle popup)
    {
        popup.Offset(-window.Left, -window.Top);
        popup.Inflate(-4, -4);
        if (popup.Width < 40 || popup.Height < 30 ||
            !new Rectangle(Point.Empty, bitmap.Size).Contains(popup))
        {
            Console.WriteLine("SKIP dropdown pixel assertion: the popup was not fully inside the captured window.");
            return;
        }

        int samples = 0;
        long light = 0;
        for (int y = popup.Top; y < popup.Bottom; y += 4)
        for (int x = popup.Left; x < popup.Right; x += 4)
        {
            Color color = bitmap.GetPixel(x, y);
            light += (color.R * 2126 + color.G * 7152 + color.B * 722) / 10_000;
            samples++;
        }
        double mean = (double)light / samples;
        if (mean >= 130)
            throw new InvalidOperationException($"The captured dark dropdown used a light surface (mean brightness {mean:F0}/255).");
        Console.WriteLine($"PASS the visible dropdown surface is dark ({mean:F0}/255 mean brightness)");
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint handle);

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
