using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunSettingsCategoryTests(string output, bool publicFrames = false, bool preferenceClicks = false)
    {
        Directory.CreateDirectory(output);
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var store = new UpdateSettingsStore(Path.Combine(Path.GetFullPath(output), "settings.json"));
        SetKeyboardField(app, "_settingsStore", store);
        var original = app.UpdateSettings.Clone();
        app.UpdateSettings.SettingsCategory = "invalid-category";
        SetApplicationDisplayMode(app, ApplicationDisplayMode.Complete);
        var window = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        Console.WriteLine("Settings test window ready.");
        try
        {
            T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            void VerifyPreferenceMenu(Window owner, string capture)
            {
                var selector = (ComboBox)owner.FindName("LanguageComboBox");
                selector.BringIntoView();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                foreach (var name in new[] { "ThemeComboBox", "ApplicationDisplayModeComboBox", "LanguageComboBox" })
                {
                    var box = (ComboBox)owner.FindName(name);
                    var hit = (UIElement)box.InputHitTest(new Point(box.ActualWidth / 2, box.ActualHeight / 2));
                    var click = RaiseDriverPreviewClick(hit);
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
                    InteractionAssert(click.Handled && box.IsDropDownOpen, $"{name} did not open from a pointer press.");
                    if (box != selector) box.IsDropDownOpen = false;
                }
                var selected = selector.SelectedValue;
                try
                {
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(160));
                    var popup = (System.Windows.Controls.Primitives.Popup)selector.Template.FindName("PART_Popup", selector);
                    var menu = (FrameworkElement)popup.Child;
                    InteractionAssert(selector.IsDropDownOpen && popup.IsOpen && menu.IsVisible &&
                        FindVisualDescendants<ComboBoxItem>(menu).Count(x => x.IsVisible) == selector.Items.Count,
                        "The language menu must show all choices.");
                    SavePreviewVisual(menu, Path.Combine(output, $"language-{capture}.png"));
                    var scroll = FindVisualDescendants<ScrollViewer>(menu).First();
                    InteractionAssert(scroll.ScrollableHeight < 1 && scroll.ScrollableWidth < 1,
                        "The language menu unnecessarily scrolls at the default text size.");
                }
                finally { selector.IsDropDownOpen = false; }
                InteractionAssert(Equals(selected, selector.SelectedValue), "Opening the menu changed the language.");
            }

            void VerifyPairs(Window owner, string category, string? capture = null)
            {
                var page = (ScrollViewer)owner.FindName(category + "SettingsScrollViewer");
                owner.UpdateLayout();
                T ById<T>(string id) where T : FrameworkElement => FindVisualDescendants<T>(page)
                    .Single(control => control.IsVisible && AutomationProperties.GetAutomationId(control) == id);
                ComboBox ByPath(string path) => FindVisualDescendants<ComboBox>(page).Single(control =>
                    control.IsVisible && System.Windows.Data.BindingOperations.GetBinding(control,
                        ComboBox.SelectedItemProperty)?.Path.Path == path);
                void Pair(FrameworkElement left, FrameworkElement right, string name, int top)
                {
                    var a = left.TranslatePoint(default, page);
                    var b = right.TranslatePoint(default, page);
                    InteractionAssert(Math.Abs(a.Y - b.Y) <= 1 && Math.Abs(left.ActualHeight - right.ActualHeight) <= 1 &&
                        Math.Abs(left.ActualWidth - right.ActualWidth) <= 2 && left.ActualWidth > 95 &&
                        b.X - a.X - left.ActualWidth is >= 6 and <= 10 && b.X + right.ActualWidth <= page.ActualWidth + 1,
                        $"{owner.GetType().Name} {name} pair misaligned: {a} {left.RenderSize} vs {b} {right.RenderSize}.");
                    if (capture is null) return;
                    page.ScrollToVerticalOffset(page.VerticalOffset + a.Y - top);
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(90));
                    owner.UpdateLayout();
                    var origin = left.TranslatePoint(default, owner);
                    var end = right.TranslatePoint(new Point(right.ActualWidth, right.ActualHeight), owner);
                    var path = Path.Combine(output, $"pair-{capture}-{name}.png");
                    SaveWindowRender(owner, path);
                    File.WriteAllText(Path.ChangeExtension(path, "bounds"),
                        $"{(int)origin.X} {(int)origin.Y} {(int)Math.Round(end.X - origin.X)} {(int)Math.Round(end.Y - origin.Y)}");
                }
                switch (category)
                {
                    case "Application":
                        Pair(ById<Button>("CustomizePreviewToolbarButton"), ById<Button>("CustomizePreviewStatusBarButton"), "bars", 70);
                        if (owner == window)
                            Pair(ById<Button>("NekoDropAutoButton"), ById<Button>("NekoDropBrowseButton"), "files", 130);
                        break;
                    case "Projection":
                        Pair(ById<Button>("MfgRelease"), ById<Button>("MfgImport"), "gpu", 110);
                        Pair(ByPath("SelectedResolutionPreset"), ByPath("SelectedFrameRate"), "render", 105);
                        Pair(ById<ComboBox>("WirelessResolutionComboBox"), ById<ComboBox>("WirelessFrameRateComboBox"), "wireless", 160);
                        Pair(ById<TextBox>("WirelessReceiverNameTextBox"), ById<TextBox>("WirelessRaopPortTextBox"), "receiver", 200);
                        InteractionAssert(ById<ComboBox>("WirelessResolutionComboBox").TranslatePoint(default, page).Y <
                            ById<TextBox>("WirelessReceiverNameTextBox").TranslatePoint(default, page).Y,
                            "Wireless resolution and frame rate must appear above the receiver name and port.");
                        InteractionAssert(!FindVisualDescendants<CheckBox>(page).Any(box =>
                            AutomationProperties.GetAutomationId(box) == "ClickWakeCheckBox") &&
                            !FindVisualDescendants<TextBlock>(page).Any(text =>
                                System.Windows.Data.BindingOperations.GetBinding(text, TextBlock.TextProperty)?.Path.Path
                                    is "MediaCastReceiverName" or "MediaCastStatus"),
                            "Always-on wake and video receiver status must stay out of settings.");
                        var protocols = ById<ListBox>("WirelessBackendList");
                        if (owner.FindName("UsbProjectionModeList") is ListBox { IsVisible: true } wired)
                        {
                            var first = wired.TranslatePoint(default, page);
                            var second = protocols.TranslatePoint(default, page);
                            InteractionAssert(Math.Abs(first.X - second.X) <= 1 && Math.Abs(wired.ActualWidth - protocols.ActualWidth) <= 1 &&
                                second.Y - first.Y - wired.ActualHeight is >= 10 and <= 14,
                                "Wired and wireless protocols must align in two adjacent rows.");
                        }
                        var tabs = FindVisualDescendants<ListBoxItem>(protocols).ToArray();
                        InteractionAssert(tabs.Length == 2 && Math.Abs(tabs[0].ActualWidth - tabs[1].ActualWidth) <= 2 &&
                            tabs[0].ActualWidth > 95 && tabs[0].TranslatePoint(default, protocols).X < tabs[1].TranslatePoint(default, protocols).X &&
                            Math.Abs(tabs[0].TranslatePoint(default, protocols).Y - tabs[1].TranslatePoint(default, protocols).Y) <= 1,
                            "Wireless protocols must appear side by side in equal columns.");
                        break;
                    case "Control":
                        InteractionAssert(ById<Button>("FlowOpenButton").TranslatePoint(default, page).Y <
                            ById<Button>("NativeKeyboardVisibilityButton").TranslatePoint(default, page).Y,
                            "Workflow must precede keyboard settings.");
                        Pair(ById<Button>("NativeKeyboardVisibilityButton"), ById<Button>("OpenShortcutSettingsButton"), "keyboard", 140);
                        Pair(ByPath("SelectedBluetoothPortraitMouseDirection"), ByPath("SelectedBluetoothLandscapeMouseDirection"), "mouse", 155);
                        break;
                }
            }
            void Select(string category)
            {
                Find<RadioButton>(category + "SettingsTab").IsChecked = true;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
                window.UpdateLayout();
                foreach (var name in new[] { "Application", "Projection", "Control" })
                    InteractionAssert(Find<ScrollViewer>(name + "SettingsScrollViewer").Visibility ==
                        (name == category ? Visibility.Visible : Visibility.Collapsed),
                        "Settings selection left multiple categories visible or hid the selected one.");
            }

            InteractionAssert(Find<RadioButton>("ProjectionSettingsTab").IsChecked == true,
                "Unknown saved categories must fall back to projection.");
            KeyboardCall(window, "OnCloseDevicePanelClick", window, new RoutedEventArgs());
            KeyboardCall(window, "SetSettingsPanelVisible", true);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(500));

            if (preferenceClicks)
            {
                window.Width = Math.Min(900, SystemParameters.WorkArea.Width);
                window.Left = SystemParameters.WorkArea.Left;
                window.Top = SystemParameters.WorkArea.Top;
                Select("Application");
                VerifyPreferenceClicks(window, output);
                var secondary = new IPhoneMirror.App.Windows.ProjectionSettingsWindow(
                    (MainViewModel)KeyboardField(window, "_viewModel"), () => Task.CompletedTask,
                    () => Task.CompletedTask, () => Task.CompletedTask, () => Task.CompletedTask, () => { },
                    previewOnly: true) { Owner = window };
                secondary.Show();
                try
                {
                    ((RadioButton)secondary.FindName("ApplicationSettingsTab")).IsChecked = true;
                    VerifyPreferenceClicks(secondary, output);
                }
                finally { secondary.Close(); }
                return 0;
            }

            // Settings category persistence uses an isolated file, never the user's settings.
            app.IsUiPreviewMode = false;
            try { Select("Control"); }
            finally { app.IsUiPreviewMode = true; }
            void VerifyImageButtons(ScrollViewer pane, string name)
            {
                Button FindButton(string id) => FindVisualDescendants<Button>(pane)
                    .Single(b => AutomationProperties.GetAutomationId(b) == id);
                var left = FindButton("PushImageButton");
                var right = FindButton("PullImageButton");
                InteractionAssert(!app.UpdateSettings.ImageClipboard && left.IsEnabled && right.IsEnabled,
                    $"Manual text transfer was disabled with image copying off in {name}");
                var a = left.TranslatePoint(new Point(), pane);
                var b = right.TranslatePoint(new Point(), pane);
                InteractionAssert(Math.Abs(a.X) <= 1 && Math.Abs(b.X + right.ActualWidth - pane.ViewportWidth) <= 1 &&
                    Math.Abs(b.X - a.X - left.ActualWidth - 8) <= 1,
                    $"{name} clipboard row extends from {a.X} to {b.X + right.ActualWidth} in {pane.ViewportWidth} DIP.");
                InteractionAssert(Math.Abs(a.Y - b.Y) < 1 && a.X + left.ActualWidth < b.X &&
                    Math.Abs(left.ActualWidth - right.ActualWidth) <= 1 && left.ActualWidth > 80 &&
                    Math.Abs(left.ActualHeight - right.ActualHeight) <= 1 && left.ActualHeight >= 40,
                    $"Image transfer buttons misaligned in {name}");
                Console.WriteLine($"PASS {name} clipboard row {left.ActualWidth:F1} + {right.ActualWidth:F1} DIP");
                var panel = (FrameworkElement)VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(left));
                var offset = pane.VerticalOffset;
                panel.BringIntoView();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(250));
                SaveWindowRender(Window.GetWindow(pane), Path.Combine(output, name + "-clipboard.png"));
                pane.ScrollToVerticalOffset(offset);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
            }
            var controls = Find<ScrollViewer>("ControlSettingsScrollViewer");
            VerifySettingsWheel(controls);
            VerifyImageButtons(controls, "main");
            foreach (var name in new[] { "VisualStatus", "ImageTransferStatus", "IndependentLayoutStatus" })
            {
                var status = Find<TextBlock>(name);
                InteractionAssert(status.Visibility == Visibility.Collapsed, name + " leaves an empty line.");
                status.SetCurrentValue(TextBlock.TextProperty, "Test");
                InteractionAssert(status.Visibility == Visibility.Visible, name + " did not show feedback.");
                status.SetCurrentValue(TextBlock.TextProperty, "");
                InteractionAssert(status.Visibility == Visibility.Collapsed, name + " did not collapse.");
            }
            var ids = FindVisualDescendants<FrameworkElement>(controls)
                .Select(AutomationProperties.GetAutomationId).ToArray();
            foreach (var id in new[] { "OpenKeyboardMappingButton", "FlowOpenButton", "FrameButtonsCheckBox", "WheelZoomCheckBox", "ImageClipboardCheckBox" })
                InteractionAssert(ids.Count(value => value == id) == 1, $"Missing or duplicated control setting {id}");
            InteractionAssert(!ids.Contains("GameControlCheckBox"), "Game controls belong in the keyboard mapping editor.");
            var pointer = FindVisualDescendants<ComboBox>(Find<ScrollViewer>("ControlSettingsScrollViewer"))
                .Single(box => AutomationProperties.GetAutomationId(box) == "BluetoothPointerModePicker");
            InteractionAssert(pointer.IsVisible && pointer.Items.Count == 3 &&
                pointer.SelectedValue is BluetoothPointerMode.Hidden &&
                pointer.Items.Cast<ComboBoxItem>().Select(item => item.Tag).Distinct().Count() == 3,
                "Bluetooth mouse control must expose one three-way selector.");
            pointer.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            var pointerModel = (MainViewModel)KeyboardField(window, "_viewModel");
            InteractionAssert(app.UpdateSettings.PointerMode == BluetoothPointerMode.Visual &&
                pointerModel.VisualPointer && pointerModel.ShowDesktopPointer &&
                !pointerModel.BluetoothWindowMouseEnabled && (bool)KeyboardField(window, "_bluetoothWindowMouseEnabled"),
                "Selecting visual mode must use desktop targeting with the relative HID report map.");
            pointer.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
            InteractionAssert(!pointerModel.VisualPointer && !pointerModel.ShowDesktopPointer &&
                !(bool)KeyboardField(window, "_bluetoothWindowMouseEnabled"), "Hidden mode left visual aiming active.");
            var legacy = UpdateSettingsStore.DeserializeSettings(
                """{"BluetoothWindowMouseEnabled":true,"VisualPointer":true,"UseNekoDropForFileDrops":true}""");
            InteractionAssert(legacy.PointerMode == BluetoothPointerMode.Absolute &&
                legacy.FileTransfer == FileTransferMethod.NekoDrop &&
                UpdateSettingsStore.DeserializeSettings("""{"VisualPointer":true}""").PointerMode == BluetoothPointerMode.Visual,
                "Legacy pointer and file drop preferences migrated incorrectly.");
            InteractionAssert(store.Load().SettingsCategory == "control" &&
                app.UpdateSettings.Clone().SettingsCategory == "control",
                "The selected category did not survive save/load/clone.");
            Console.WriteLine("Category save/load verified.");
            KeyboardCall(window, "OnCloseSettingsPanelClick", window, new RoutedEventArgs());
            KeyboardCall(window, "SetSettingsPanelVisible", true);
            Console.WriteLine("Reopened settings.");
            InteractionAssert(Find<RadioButton>("ControlSettingsTab").IsChecked == true,
                "Reopening settings discarded the selected category.");
            Select("Projection");
            InteractionAssert(Find<RadioButton>("ProjectionSettingsTab").IsChecked == true,
                "The projection settings tab did not select its page.");
            var usbRows = FindVisualDescendants<CheckBox>(Find<ScrollViewer>("ProjectionSettingsScrollViewer")).ToList();
            var preview = usbRows.Single(toggle => AutomationProperties.GetAutomationId(toggle) == "UsbAutoPreviewButton");
            var automaticUsb = usbRows.Single(toggle => AutomationProperties.GetAutomationId(toggle) == "UsbAutoMirroringButton");
            var camera = usbRows.Single(toggle => AutomationProperties.GetAutomationId(toggle) == "UsbAutoVirtualCameraButton");
            InteractionAssert(new[] { automaticUsb, preview, camera }.All(toggle => toggle.IsVisible &&
                toggle.IsChecked == false && toggle.Template.FindName("Track", toggle) is Border) &&
                usbRows.All(toggle => AutomationProperties.GetAutomationId(toggle) != "UsbHealthMonitorButton"),
                "Projection must expose three automatic actions and leave battery monitoring in App.");
            Select("Application");
            var appRows = FindVisualDescendants<CheckBox>(Find<ScrollViewer>("ApplicationSettingsScrollViewer")).ToList();
            var monitor = appRows.Single(toggle => AutomationProperties.GetAutomationId(toggle) == "UsbHealthMonitorButton");
            InteractionAssert(monitor.IsVisible && monitor.IsChecked == true &&
                appRows.All(toggle => !AutomationProperties.GetAutomationId(toggle).StartsWith("UsbAuto", StringComparison.Ordinal)),
                "App must expose monitoring directly without duplicating automatic actions.");
            app.IsUiPreviewMode = false;
            try
            {
                monitor.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                Select("Projection");
                preview.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                InteractionAssert(store.Load() is { UsbAutoPreview: true, UsbHealthMonitoring: false },
                    "USB monitor and preview settings did not persist independently.");
                preview.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                monitor.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            }
            finally { app.IsUiPreviewMode = true; }
            automaticUsb.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            InteractionAssert(app.UpdateSettings.UsbAutoMirroring,
                "The projection switch did not enable automatic USB mirroring.");
            automaticUsb.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            InteractionAssert(!app.UpdateSettings.UsbAutoMirroring,
                "The projection switch did not turn off automatic USB mirroring.");

            var phoneFrameToggle = Find<CheckBox>("ProjectionPhoneFrameCheckBox");
            InteractionAssert(FindVisualDescendants<CheckBox>(Find<ScrollViewer>("ProjectionSettingsScrollViewer"))
                .All(toggle => toggle != phoneFrameToggle), "Projection must not duplicate the independent frame preference.");
            Select("Application");
            var applicationPage = Find<ScrollViewer>("ApplicationSettingsScrollViewer");
            VerifySettingsWheel(applicationPage);
            var language = Find<ComboBox>("LanguageComboBox");
            InteractionAssert(language.Items.OfType<ComboBoxItem>().Any(item =>
                Equals(item.Tag, "es-ES") && Equals(item.Content, "Español")),
                "Español is missing from the app language selector.");
            var mainColorPicker = Find<ComboBox>("ProjectionFrameColorComboBox");
            void VerifyColorSpacing(ComboBox box)
            {
                var panel = (StackPanel)box.Parent;
                var label = (TextBlock)panel.Children[panel.Children.IndexOf(box) - 2];
                var gap = box.TranslatePoint(new Point(), panel).Y -
                          label.TranslatePoint(new Point(0, label.ActualHeight), panel).Y;
                InteractionAssert(gap >= 7 && label.Margin.Top >= 12 &&
                    FindVisualDescendants<CheckBox>(panel).Any(item =>
                        AutomationProperties.GetAutomationId(item) == "ProjectionPhoneFrameCheckBox"),
                    $"Frame color picker spacing or group is incorrect ({gap:F1}).");
            }
            VerifyColorSpacing(mainColorPicker);
            InteractionAssert(FindVisualDescendants<CheckBox>(applicationPage).Contains(phoneFrameToggle) &&
                FindVisualDescendants<ComboBox>(applicationPage).Contains(mainColorPicker),
                "The independent frame switch and body color must be in the Application category.");
            var previewAppearance = Find<ContentControl>("MainPreviewAppearanceSection");
            var previewSwitches = FindVisualDescendants<CheckBox>(previewAppearance).ToArray();
            InteractionAssert(previewSwitches.Length == 2 && previewSwitches.All(toggle =>
                toggle.Template.FindName("Track", toggle) is Border),
                "The application preview options must show the two switch rows.");
            var mainCorners = previewSwitches[0];
            var mainFrame = previewSwitches[1];
            app.IsUiPreviewMode = false;
            try
            {
                InteractionAssert(mainCorners.IsChecked == true && mainFrame.IsChecked == true &&
                    phoneFrameToggle.IsChecked == true, "All three preview appearance options must be on by default.");
                mainFrame.IsChecked = false;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
                InteractionAssert(!store.Load().MainPreviewPhoneFrame && store.Load().PhoneFrameEnabled &&
                    phoneFrameToggle.IsChecked == true, "The main preview choice must save before connecting a phone and remain independent.");
                mainFrame.IsChecked = true;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
                mainCorners.IsChecked = false;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
                InteractionAssert(!mainFrame.IsEnabled && mainFrame.IsChecked == false &&
                    !store.Load().MainPreviewRoundedCorners && !store.Load().MainPreviewPhoneFrame,
                    "Turning off corners must save both changes and disable the frame immediately.");
                ApplyTheme(typeof(App).Assembly, AppTheme.Light);
                mainColorPicker.BringIntoView();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                SaveWindowRender(window, Path.Combine(output, "main-preview-corners-off.png"));
                mainCorners.IsChecked = true;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
            }
            finally { app.IsUiPreviewMode = true; }
            mainColorPicker.BringIntoView();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            SaveWindowRender(window, Path.Combine(output, "main-application-preview-appearance.png"));
            Select("Projection");

            // Use a synthetic, offline source; no discovery, capture or reverse control starts.
            var vm = (MainViewModel)KeyboardField(window, "_viewModel");
            // Synthetic devices exercise settings, not discovery onboarding.
            vm.Devices.CollectionChanged -= (System.Collections.Specialized.NotifyCollectionChangedEventHandler)
                Delegate.CreateDelegate(typeof(System.Collections.Specialized.NotifyCollectionChangedEventHandler), window,
                    typeof(MainWindow).GetMethod("OnDevicesCollectionChanged", KeyboardTestMembers)!);
            var device = DeviceViewModel.FromNative(new NativeDeviceInfo
            { Udid = "settings-layout-fixture", Name = "iPhone · Preview", ProductType = "iPhone13,1", State = ConnectionState.Ready });
            SetKeyboardField(vm, "_selectedDevice", device);
            vm.Devices.Add(device);
            Find<Border>("ControlPanelContent").DataContext = null;
            Find<Border>("ControlPanelContent").DataContext = vm;
            Console.WriteLine("Offline fixture ready.");
            var projectionPage = Find<ScrollViewer>("ProjectionSettingsScrollViewer");
            var previousLanguage = LocalizationService.SelectedLanguage;
            var previousTheme = ThemeService.Preference;
            var descriptionsHidden = vm.HideInterfaceDescriptions;
            SetAuditCulture("zh-CN");
            vm.HideInterfaceDescriptions = true;
            foreach (var appearance in new[] { AppTheme.Light, AppTheme.Dark })
            {
                ApplyTheme(typeof(App).Assembly, appearance);
                projectionPage.ScrollToTop();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(300));
                window.UpdateLayout();
                SaveWindowRender(window, Path.Combine(output, $"protocols-{appearance}.png"));
                var info = FindVisualDescendants<Button>(projectionPage).Single(button =>
                    AutomationProperties.GetAutomationId(button) == "ProjectionProtocolInfo");
                InteractionAssert(info.IsVisible, "Protocol help must remain visible with descriptions hidden.");
                var before = (vm.SelectedUsbProjectionMode, vm.SelectedWirelessReceiverBackend);
                bool compared = false;
                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    var guide = app.Windows.OfType<IPhoneMirror.App.Windows.ProjectionProtocolInfoWindow>().Single();
                    try
                    {
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(250));
                        var copy = FindVisualDescendants<TextBlock>(guide).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                        var table = (Grid)guide.FindName("Comparison");
                        var selected = table.Children.OfType<Border>().Where(cell =>
                            Grid.GetRow(cell) == 1 && cell.Background != null).Select(Grid.GetColumn);
                        compared = guide.Owner == window && table.ColumnDefinitions.Count == 5 &&
                            table.Children.OfType<Border>().All(cell => cell.Child is TextBlock { Text.Length: > 0 }) &&
                            table.RowDefinitions.Count == 7 && selected.SequenceEqual(new[] {
                                vm.SelectedUsbProjectionMode?.Mode == UsbProjectionMode.AirPlay ? 1 : 2,
                                vm.SelectedWirelessReceiverBackend.Backend == WirelessReceiverBackend.Original ? 3 : 4 }) &&
                            new[] { "AirPlay", "Demo", "Original", "UxPlay" }
                            .All(mode => copy.Contains(LocalizationService.Get($"Protocol{mode}Help"))) &&
                            !copy.Contains(LocalizationService.Get("SetupDetails")) &&
                            !FindVisualDescendants<Button>(guide).Any(b => b.Tag is UsbProjectionModeOption);
                        SaveWindowRender(guide, Path.Combine(output, $"protocol-help-{appearance}.png"));
                    }
                    finally { guide.Close(); }
                }));
                info.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                InteractionAssert(compared && before == (vm.SelectedUsbProjectionMode, vm.SelectedWirelessReceiverBackend),
                    "Protocol help must compare all four options without changing either selection.");
            }
            vm.HideInterfaceDescriptions = descriptionsHidden;
            SetAuditCulture(previousLanguage);
            ApplyTheme(typeof(App).Assembly, previousTheme);
            VerifySettingsWheel(projectionPage);
            double SectionPosition(string key) => FindVisualDescendants<TextBlock>(projectionPage)
                .Single(label => label.Text == LocalizationService.Get(key) && label.IsVisible)
                .TranslatePoint(new Point(), projectionPage).Y;
            window.UpdateLayout();
            InteractionAssert(SectionPosition("ProjectionProtocolTitle") < SectionPosition("PictureSettingsTitle") &&
                SectionPosition("PictureSettingsTitle") < SectionPosition("UsbActionsTitle") &&
                SectionPosition("UsbActionsTitle") < SectionPosition("IndependentWindowLayoutTitle"),
                "Protocol and picture must precede USB automatic actions and independent window layout.");
            var frameManager = (MultiDevicePreviewManager)KeyboardField(window, "_secondaryMirrors");
            TestIndependentWindowSettings(window, app, vm, device, store);
            Select("Application");
            app.IsUiPreviewMode = false;
            try
            {
                SetKeyboardField(vm, "_selectedDevice", null);
                KeyboardCall(window, "RefreshProjectionPhoneFrame");
                InteractionAssert(frameManager.GetPhoneFrameState().Available && phoneFrameToggle.IsEnabled &&
                    !Find<ComboBox>("ProjectionFrameColorComboBox").IsEnabled,
                    "The global frame switch must remain usable without a device while per-device colors remain unavailable.");
                InteractionAssert(frameManager.SetPhoneFrameAsync(true).GetAwaiter().GetResult(), "Frame preference save failed.");
                InteractionAssert(!frameManager.HasAnyOpen && frameManager.GetPhoneFrameState().Enabled &&
                    store.Load().PhoneFrameEnabled && phoneFrameToggle.IsChecked == true,
                    "Changing the global preference without a device opened a window or failed to persist/synchronize.");
                foreach (var selected in new[]
                {
                    device,
                    DeviceViewModel.FromNative(new NativeDeviceInfo
                    { Udid = "unsupported-frame-fixture", ProductType = "iPhone99,99", State = ConnectionState.Ready }, DeviceAppearance.Unknown),
                    DeviceViewModel.CreateMediaCast(),
                })
                {
                    SetKeyboardField(vm, "_selectedDevice", selected);
                    KeyboardCall(window, "RefreshProjectionPhoneFrame");
                    InteractionAssert(frameManager.GetPhoneFrameState() is { Enabled: true, Available: true } &&
                        phoneFrameToggle.IsChecked == true && phoneFrameToggle.IsEnabled &&
                        frameManager.CanSelectFrameColor == ReferenceEquals(selected, device),
                        "Changing the selected device must preserve the global switch and only gate per-device colors.");
                }
                InteractionAssert(frameManager.SetPhoneFrameAsync(false).GetAwaiter().GetResult() &&
                    !frameManager.HasAnyOpen && !store.Load().PhoneFrameEnabled && phoneFrameToggle.IsChecked == false,
                    "Disabling the global preference from a media source opened a window or failed to persist/synchronize.");
                var blockedFramePreferencePath = Path.Combine(Path.GetFullPath(output), "blocked-global-frame-parent");
                File.WriteAllText(blockedFramePreferencePath, "A file cannot hold settings.");
                SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blockedFramePreferencePath, "settings.json")));
                phoneFrameToggle.IsChecked = true;
                phoneFrameToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                InteractionAssert(!app.UpdateSettings.PhoneFrameEnabled && !frameManager.GetPhoneFrameState().Enabled &&
                    phoneFrameToggle.IsChecked == false && Find<TextBlock>("ProjectionPhoneFrameFeedback").Visibility == Visibility.Visible &&
                    !store.Load().PhoneFrameEnabled,
                    "A failed global preference save must restore the saved state and checkbox with visible feedback.");
            }
            finally
            {
                SetKeyboardField(app, "_settingsStore", store);
                SetKeyboardField(vm, "_selectedDevice", device);
                KeyboardCall(window, "RefreshProjectionPhoneFrame");
                app.IsUiPreviewMode = true;
            }
            Console.WriteLine("PASS global frame preferences persist/synchronize without a device, across sources, and roll back failed saves without starting capture.");

            var frameSettings = new IPhoneMirror.App.Windows.ProjectionSettingsWindow(vm,
                () => Task.CompletedTask, () => Task.CompletedTask,
                () => Task.CompletedTask, () => Task.CompletedTask, () => { });
            frameManager.ConfigurePhoneFrameSettings(frameSettings);
            frameSettings.Show();
            var videoState = (DeviceCaptureState)KeyboardCall(vm, "GetOrCreateDeviceState", device)!;
            // A discovery tick republishes AdvancedSettingsVisibility even when it hasn't changed.
            // Exercise the actual notification path, including deferred WPF scrolling.
            Select("Control");
            var floatingControl = (RadioButton)frameSettings.FindName("ControlSettingsTab");
            floatingControl.IsChecked = true;
            var floatingScroll = (ScrollViewer)frameSettings.FindName("ControlSettingsScrollViewer");
            foreach (var view in new Window[] { window, frameSettings })
            {
                var modes = FindVisualDescendants<ComboBox>(view).Single(c =>
                    AutomationProperties.GetAutomationId(c) == "DefaultControlMethodComboBox");
                view.UpdateLayout();
                var input = FindVisualDescendants<ListBox>(view).Single(list =>
                    AutomationProperties.GetAutomationId(list) == "ControlInputModePicker");
                InteractionAssert(input.TranslatePoint(default, view).Y < modes.TranslatePoint(default, view).Y,
                    "The wired and wireless input picker must come first.");
                foreach (var key in new[] { "ControlFallback", "ShowControlConfirmation", "AutoControlEnabled", "QuietControlConnection" })
                    InteractionAssert(FindVisualDescendants<CheckBox>(view).Single(c =>
                        AutomationProperties.GetAutomationId(c) == key).IsVisible, "Missing connection setting " + key);
                modes.IsDropDownOpen = true;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                var names = new HashSet<string>();
                foreach (var option in vm.ControlMethods)
                {
                    var item = (ComboBoxItem)modes.ItemContainerGenerator.ContainerFromItem(option);
                    var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(item);
                    InteractionAssert(peer?.GetName() == option.Label && names.Add(option.Label),
                        $"Auto control option must expose its visible name in {view.GetType().Name}.");
                }
                modes.IsDropDownOpen = false;
            }
            Console.WriteLine("PASS distinct accessible auto control names in both settings windows.");
            vm.EnableAdvancedMode();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(200));
            InteractionAssert(vm.AdvancedSettingsVisibility == Visibility.Visible,
                "The USB fixture must expose advanced settings.");
            foreach (var category in new[] { "Control", "Application", "Projection" })
            {
                Select(category);
                var page = Find<ScrollViewer>(category + "SettingsScrollViewer");
                page.ScrollToVerticalOffset(96);
                floatingScroll.ScrollToVerticalOffset(140);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(150));
                var categoryOffset = page.VerticalOffset;
                var floatingOffset = floatingScroll.VerticalOffset;
                var savedCategory = app.UpdateSettings.SettingsCategory;
                for (var i = 0; i < 3; i++) KeyboardCall(vm, "NotifySelectedDeviceProperties");
                AdvanceDispatcher(TimeSpan.FromMilliseconds(250));
                InteractionAssert(Find<RadioButton>(category + "SettingsTab").IsChecked == true &&
                    app.UpdateSettings.SettingsCategory == savedCategory &&
                    Math.Abs(page.VerticalOffset - categoryOffset) < 1 && floatingControl.IsChecked == true &&
                    Math.Abs(floatingScroll.VerticalOffset - floatingOffset) < 1,
                    $"Device refresh moved the {category} page or the standalone control page.");
                if (category == "Control") SaveWindowRender(window, Path.Combine(output, "control-after-refresh.png"));
            }
            InteractionAssert(Find<Button>("AdvancedSettingsCard").IsVisible, "Advanced USB settings disappeared.");
            var captureAction = Find<Button>("CaptureActionButton");
            var startAction = (Button)frameSettings.FindName("StartMirroringButton");
            videoState.IsStopping = true;
            KeyboardCall(vm, "NotifyCaptureSessionChanged");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(150));
            foreach (var action in new[] { captureAction, startAction })
                InteractionAssert(!action.IsEnabled && Equals(action.Content, LocalizationService.Get("CaptureStopping")),
                    "A session still being cleaned up offered Start.");
            SaveWindowRender(window, Path.Combine(output, "stopping-state.png"));
            videoState.IsStopping = false;
            KeyboardCall(vm, "NotifyCaptureSessionChanged");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            foreach (var action in new[] { captureAction, startAction })
                InteractionAssert(action.IsEnabled && Equals(action.Content, LocalizationService.Get("StartMirroring")),
                    "Start did not return after session cleanup.");
            Console.WriteLine("PASS cleanup and ready state in main and floating windows.");
            KeyboardCall(vm, "set_IsAdvancedMode", false);
            Console.WriteLine("PASS device refresh preserves settings category and scroll offsets with advanced mode enabled.");
            // Measure the actual rate controls after the scroll test left this window on Control.
            ((RadioButton)frameSettings.FindName("ProjectionSettingsTab")).IsChecked = true;
            DrainDispatcher();
            frameSettings.UpdateLayout();
            var mainInterpolation = Find<IPhoneMirror.App.Controls.FrameInterpolationSettings>("InterpolationSettings");
            var floatingInterpolation = (IPhoneMirror.App.Controls.FrameInterpolationSettings)frameSettings.FindName("InterpolationSettings");
            var interpolationToggle = (CheckBox)mainInterpolation.FindName("EnableInterpolation");
            var rate = (TextBox)floatingInterpolation.FindName("TargetRate");
            var limit = Find<ComboBox>("FrameRateComboBox");
            app.IsUiPreviewMode = false;
            try
            {
                InteractionAssert(interpolationToggle.IsChecked == false && rate.IsEnabled && limit.IsEnabled,
                    "Interpolation must be opt-in.");
                interpolationToggle.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                DrainDispatcher();
                InteractionAssert(rate.IsEnabled && !limit.IsEnabled && rate.Text == "120",
                    "Interpolation should override the local limit in both settings windows.");
                foreach (var panel in new[] { mainInterpolation, floatingInterpolation })
                {
                    var action = (Button)panel.FindName("DownloadFrames");
                    var install = (StackPanel)panel.FindName("FrameDownloadPanel");
                    InteractionAssert(install.Visibility == (vm.HasRifeLite ? Visibility.Collapsed : Visibility.Visible) &&
                        action.Content as string == vm.FrameDownloadAction, "Inconsistent component installation state.");
                }
                if (!vm.HasRifeLite)
                {
                    Select("Projection");
                    var frameScroll = Find<ScrollViewer>("ProjectionSettingsScrollViewer");
                    frameScroll.ScrollToVerticalOffset(frameScroll.VerticalOffset + mainInterpolation.TranslatePoint(default, frameScroll).Y - 16);
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
                    SaveWindowRender(window, Path.Combine(output, "generation-download.png"));
                    var origin = mainInterpolation.TranslatePoint(default, window);
                    File.WriteAllText(Path.Combine(output, "generation-download.bounds"),
                        $"{(int)origin.X} {(int)origin.Y} {(int)mainInterpolation.ActualWidth} {(int)mainInterpolation.ActualHeight}");
                    foreach (var panel in new[] { mainInterpolation, floatingInterpolation })
                    {
                        var action = (Button)panel.FindName("DownloadFrames");
                        var help = (TextBlock)panel.FindName("DownloadDescription");
                        InteractionAssert(action.IsEnabled && action.Content as string == vm.FrameDownloadAction
                            && help.Visibility == (vm.HideInterfaceDescriptions ? Visibility.Collapsed : Visibility.Visible),
                            "Download button or help did not match the initial settings.");
                    }
                }
                if (publicFrames)
                {
                    InteractionAssert(!vm.HasRifeLite && FrameComponents.OfflinePackage() is null &&
                        !Directory.Exists(Path.Combine(output, "components")), "Public UI test needs a fresh cache and no ZIP.");
                    app.UpdateSettings.AllowMirrorFallback = true;
                }
                if (!vm.HasRifeLite && (publicFrames || FrameComponents.OfflinePackage() is not null))
                {
                    SetKeyboardField(vm, "_frameCacheRoot", Path.GetFullPath(Path.Combine(output, "components")));
                    ((Button)floatingInterpolation.FindName("DownloadFrames")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    InteractionAssert(vm.FrameDownloadAction == LocalizationService.Get("Cancel"),
                        "The shared action must support cancellation during installation.");
                    for (var attempt = 0; attempt < (publicFrames ? 12000 : 1200) && vm.FrameDownloadAction == LocalizationService.Get("Cancel"); attempt++)
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
                    DrainDispatcher();
                    InteractionAssert(vm.HasRifeLite && vm.HasRife && new[] { mainInterpolation, floatingInterpolation }
                        .All(panel => ((StackPanel)panel.FindName("FrameDownloadPanel")).Visibility == Visibility.Collapsed),
                        "One click must install both RIFE models and hide both download panels. " + vm.FrameDownloadStatus);
                    if (publicFrames)
                        InteractionAssert(FrameComponents.FindInstalled(Path.GetFullPath(Path.Combine(output, "components"))) is not null,
                            "Public component did not pass disk verification.");
                    Console.WriteLine("PASS install from standalone settings updates both windows.");
                }
                void EditRate(string text)
                {
                    rate.SetCurrentValue(TextBox.TextProperty, text);
                    rate.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                    DrainDispatcher();
                }
                Select("Projection");
                var probe = vm.ProbeInterpolationAdaptersAsync();
                for (var i = 0; i < 200 && !probe.IsCompleted; ++i) AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
                InteractionAssert(probe.IsCompletedSuccessfully, "GPU discovery failed or did not complete.");
                var ratePolicy = (ListBox)mainInterpolation.FindName("RatePolicy");
                var initialWidth = ratePolicy.ActualWidth;
                InteractionAssert(initialWidth > 0, "Rate policy is not laid out.");
                var originalVisibility = vm.HideInterfaceDescriptions;
                foreach (var index in new[] { 1, 2, 3, 0 })
                {
                    ratePolicy.SetCurrentValue(ListBox.SelectedIndexProperty, index);
                    DrainDispatcher();
                    InteractionAssert(Math.Abs(ratePolicy.ActualWidth - initialWidth) <= 1,
                        "Switching rates moved the multiplier buttons.");
                    var multiplier = index == 0 ? 0 : index + 1;
                    if (index != 0) KeyboardCall(vm, "UpdateInterpolationTarget", 60 * multiplier);
                    foreach (var hidden in new[] { true, false })
                    {
                        vm.HideInterfaceDescriptions = hidden;
                        DrainDispatcher();
                        foreach (var panel in new[] { mainInterpolation, floatingInterpolation })
                        {
                            var help = (TextBlock)panel.FindName("RateDescription");
                            InteractionAssert(help.Visibility == (hidden ? Visibility.Collapsed : Visibility.Visible) &&
                                help.Text == LocalizationService.Get(index == 0 ? "InterpolationCustomHelp" : "InterpolationFixedHelp"),
                                "Rate policy help must follow the policy and visibility preference.");
                        }
                    }
                    InteractionAssert(rate.IsReadOnly == (index != 0) && rate.Text == "120" &&
                        ((Grid)floatingInterpolation.FindName("CustomRate")).Visibility == (index == 0 ? Visibility.Visible : Visibility.Collapsed) &&
                        videoState.PreviewInterpolation.Multiplier == multiplier &&
                        store.Load().DeviceVideoPreferences[device.Udid].InterpolationMultiplier == multiplier,
                        "Fixed rate policy must persist, show its live target and preserve the custom rate.");
                }
                vm.HideInterfaceDescriptions = originalVisibility;
                var modeSelector = (ComboBox)floatingInterpolation.FindName("Mode");
                var gpuSelector = (ComboBox)mainInterpolation.FindName("Adapter");
                InteractionAssert(gpuSelector.Items.Count >= 1 && modeSelector.Items.Count == 5, "Missing GPU or mode options.");
                gpuSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, gpuSelector.Items.Count - 1);
                var gpu = ((PreviewAdapterOption)gpuSelector.SelectedItem).Key;
                Console.WriteLine("GPU choices: " + string.Join(", ", vm.PreviewAdapters.Select(adapter => $"{adapter.Label} capabilities={adapter.Capabilities}")));
                var previousDescriptions = vm.HideInterfaceDescriptions;
                foreach (var mode in new[] { 1, 2, 0, 2 })
                {
                    modeSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, mode);
                    vm.HideInterfaceDescriptions = mode is 0 or 2;
                    DrainDispatcher();
                    var descriptions = new[] { "InterpolationAutoHelp", "InterpolationRifeLiteHelp", "InterpolationRifeHelp" };
                    foreach (var panel in new[] { mainInterpolation, floatingInterpolation })
                    {
                        var description = (TextBlock)panel.FindName("ModeDescription");
                        InteractionAssert(description.Text == LocalizationService.Get(descriptions[mode]) &&
                            description.Visibility == (vm.HideInterfaceDescriptions ? Visibility.Collapsed : Visibility.Visible),
                            "Conditional mode help must follow the mode and description preference.");
                    }
                }
                InteractionAssert(((ComboBoxItem)modeSelector.Items[3]).IsEnabled == vm.HasDlss &&
                    ((ComboBoxItem)modeSelector.Items[4]).IsEnabled == vm.HasFsr,
                    "NVIDIA mode availability must match the installed GPUs.");
                EditRate("143");
                foreach (var mode in new[] { 3, 4 })
                {
                    if (!((ComboBoxItem)modeSelector.Items[mode]).IsEnabled) continue;
                    var engine = mode == 3 ? 11 : 12;
                    var incompatible = vm.PreviewAdapters.FirstOrDefault(a => !a.Supports(engine));
                    if (incompatible != null) vm.SelectedInterpolationAdapter = incompatible;
                    modeSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, mode);
                    DrainDispatcher();
                    if (incompatible != null)
                        InteractionAssert(vm.SelectedInterpolationAdapter?.Key == 0,
                            "Selecting a new engine must release an incompatible adapter.");
                    var copy = new DeviceCaptureState { Udid = device.Udid };
                    store.Load().DeviceVideoPreferences[device.Udid].Apply(copy);
                    InteractionAssert(copy.PreviewInterpolation.Mode == engine && copy.PreviewInterpolation.Multiplier == 2 &&
                        copy.InterpolationFps == 143 && copy.InterpolationMultiplier == 0 &&
                        vm.SelectedInterpolationAdapter?.Supports(engine) == true, "Incorrect SDK settings.");
                    var compatible = vm.PreviewAdapters.First(a => a.Key != 0 && a.Supports(engine));
                    vm.SelectedInterpolationAdapter = compatible;
                    DrainDispatcher();
                    InteractionAssert(gpuSelector.SelectedItem == compatible, "Explicit GPU selection failed.");
                    gpuSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
                    DrainDispatcher();
                    InteractionAssert(vm.InterpolationMode == mode && videoState.InterpolationAdapter == 0 &&
                        store.Load().DeviceVideoPreferences[device.Udid].InterpolationMode == engine,
                        "Selecting Auto GPU lost the selected provider.");
                    foreach (var adapter in vm.PreviewAdapters.Where(a => !a.Supports(engine)))
                    {
                        InteractionAssert(!adapter.IsCompatible, "An unsupported GPU is selectable.");
                        vm.SelectedInterpolationAdapter = adapter;
                        InteractionAssert(vm.InterpolationMode == mode && videoState.InterpolationAdapter == 0,
                            "An incompatible GPU replaced the selected engine.");
                    }
                    foreach (var hidden in new[] { false, true })
                    {
                        vm.HideInterfaceDescriptions = hidden;
                        KeyboardCall(vm, "UpdateInterpolationTarget", 120);
                        KeyboardCall(vm, "UpdateInterpolationStatus", hidden ? 8U : (uint)engine);
                        DrainDispatcher();
                        foreach (var panel in new[] { mainInterpolation, floatingInterpolation })
                        {
                            var help = (TextBlock)panel.FindName("ModeDescription");
                            var rateHelp = (TextBlock)panel.FindName("RateDescription");
                            InteractionAssert(panel.FindName("ActiveMode") == null, "Live readings belong below the preview.");
                            var policy = (ListBox)panel.FindName("RatePolicy");
                            var key = mode == 3 ? "InterpolationDlss" : "InterpolationFsr";
                            var fixedRate = (TextBlock)panel.FindName("FixedRate");
                            var label = (TextBlock)panel.FindName("RateLabel");
                            double Center(TextBlock text) => text.TranslatePoint(new Point(0, text.ActualHeight / 2), panel).Y;
                            var dlssRate = (ComboBox)panel.FindName("DlssRate");
                            InteractionAssert((dlssRate.Visibility == Visibility.Visible) == (mode == 3) &&
                                (mode == 3 ? dlssRate.Items.Count == 6 && dlssRate.SelectedIndex == 1 :
                                label.ActualHeight > 0 && fixedRate.ActualHeight > 0 &&
                                Math.Abs(Center(label) - Center(fixedRate)) <= 1), "Invalid DLSS or FSR rate selector.");
                            InteractionAssert(fixedRate.Visibility == Visibility.Visible &&
                                policy.Visibility == Visibility.Collapsed && !policy.IsEnabled && policy.SelectedIndex == 1 && rate.IsReadOnly &&
                                ((Grid)panel.FindName("CustomRate")).Visibility == Visibility.Collapsed && rate.Text == "143" && help.Text == LocalizationService.Get(key + "Help") &&
                                rateHelp.Text == LocalizationService.Get(mode == 3 ? "DlssRateHelp" : "InterpolationDoubleHelp") &&
                                help.Visibility == (hidden ? Visibility.Collapsed : Visibility.Visible) &&
                                rateHelp.Visibility == help.Visibility &&
                                vm.InterpolationWarningVisibility == (hidden ? Visibility.Visible : Visibility.Collapsed) &&
                                vm.InterpolationStatus == (hidden ? LocalizationService.Get(key + "Error") :
                                    LocalizationService.Format("InterpolationActiveFormat", LocalizationService.Get(key))),
                                "SDK descriptions, fixed rate or status did not follow the selected engine.");
                        }
                    }
                    if (mode == 3)
                    {
                        var selector = (ComboBox)floatingInterpolation.FindName("DlssRate");
                        foreach (var index in new[] { 0, 2, 3, 4, 5, 1 })
                        {
                            selector.SetCurrentValue(ComboBox.SelectedIndexProperty, index);
                            DrainDispatcher();
                            store.Load().DeviceVideoPreferences[device.Udid].Apply(copy);
                            InteractionAssert(copy.PreviewInterpolation.Multiplier == (index == 0 ? 0 : index + 1) &&
                                ((ComboBox)mainInterpolation.FindName("DlssRate")).SelectedIndex == index,
                                "DLSS selection must persist and update both windows.");
                        }
                    }
                    modeSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, 2);
                    DrainDispatcher();
                    InteractionAssert(ratePolicy.IsEnabled && !rate.IsReadOnly && rate.Text == "143",
                        "Switching back to RIFE must restore the custom rate.");
                }
                modeSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
                vm.HideInterfaceDescriptions = false;
                EditRate("144");
                Select("Projection");
                var generationScroll = Find<ScrollViewer>("ProjectionSettingsScrollViewer");
                generationScroll.ScrollToVerticalOffset(generationScroll.VerticalOffset + mainInterpolation.TranslatePoint(default, generationScroll).Y - 16);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
                SaveWindowRender(window, Path.Combine(output, "generation-custom.png"));
                if (vm.HasDlss || vm.HasFsr) modeSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, vm.HasDlss ? 3 : 4);
                Select("Projection");
                VerifyPairs(window, "Projection", "gpu");
                var videoPage = Find<ScrollViewer>("ProjectionSettingsScrollViewer");
                videoPage.ScrollToVerticalOffset(videoPage.VerticalOffset +
                    mainInterpolation.TranslatePoint(default, videoPage).Y - 16);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
                var panelOrigin = mainInterpolation.TranslatePoint(default, window);
                SaveWindowRender(window, Path.Combine(output, "generation.png"));
                File.WriteAllText(Path.Combine(output, "generation.bounds"),
                    $"{(int)panelOrigin.X} {(int)panelOrigin.Y} {(int)mainInterpolation.ActualWidth} {(int)mainInterpolation.ActualHeight}");
                Select("Application");
                vm.HideInterfaceDescriptions = previousDescriptions;
                modeSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, 2);
                gpuSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, gpuSelector.Items.Count - 1);
                DrainDispatcher();
                EditRate("143");
                var saved = store.Load().DeviceVideoPreferences[device.Udid];
                var restored = new DeviceCaptureState { Udid = device.Udid };
                foreach (var oldMode in new[] { 1, 2, 3, 4, 7 })
                {
                    (saved with { InterpolationMode = oldMode }).Apply(restored);
                    InteractionAssert(restored.InterpolationMode == 0 && restored.InterpolationFps == 143,
                        "Retired engine IDs must migrate to auto without discarding the target.");
                }
                saved.Apply(restored);
                InteractionAssert(restored.PreviewInterpolation == new PreviewInterpolationOptions(143, 6, gpu) &&
                    videoState.PreviewInterpolation == restored.PreviewInterpolation &&
                    ((TextBox)mainInterpolation.FindName("TargetRate")).Text == "143",
                    "A custom target must persist and update both previews.");
                foreach (var invalid in new[] { "0", "1001", "x", "" })
                {
                    EditRate(invalid);
                    InteractionAssert(videoState.PreviewInterpolation.Fps == 143 &&
                        vm.SettingsStatus == LocalizationService.Get("InterpolationInvalidRate"),
                        "Invalid frame rate replaced the saved rate or failed to report an error.");
                }
                interpolationToggle.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                DrainDispatcher();
                InteractionAssert(videoState.PreviewInterpolation.Fps == 0 && limit.IsEnabled &&
                    rate.IsEnabled && store.Load().DeviceVideoPreferences[device.Udid] is
                        { InterpolationEnabled: false, InterpolationFps: 143 },
                    "Turning interpolation off should restore the normal cap and remember the target.");
                gpuSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
                modeSelector.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
                Console.WriteLine("PASS GPU interpolation, custom target, validation and persistence in both settings windows.");
            }
            finally { app.IsUiPreviewMode = true; }
            ((RadioButton)frameSettings.FindName("ControlSettingsTab")).IsChecked = true;
            frameSettings.UpdateLayout();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(300));
            VerifyImageButtons((ScrollViewer)frameSettings.FindName("ControlSettingsScrollViewer"), "floating");
            CheckBox FrameButtonToggle(Window surface) => FindVisualDescendants<CheckBox>(surface)
                .Single(item => AutomationProperties.GetAutomationId(item) == "FrameButtonsCheckBox");
            app.IsUiPreviewMode = false;
            try
            {
                FrameButtonToggle(frameSettings).SetCurrentValue(CheckBox.IsCheckedProperty, false);
                DrainDispatcher();
                InteractionAssert(!store.Load().FrameButtonsEnabled && !app.UpdateSettings.Clone().FrameButtonsEnabled &&
                    FrameButtonToggle(window).IsChecked == false, "Frame button opt-out must persist and reach the main window.");
                FrameButtonToggle(window).SetCurrentValue(CheckBox.IsCheckedProperty, true);
                DrainDispatcher();
                InteractionAssert(store.Load().FrameButtonsEnabled && FrameButtonToggle(frameSettings).IsChecked == true,
                    "Re-enabling frame buttons must reach standalone settings.");
            }
            finally { app.IsUiPreviewMode = true; }
            foreach (var tab in new[] { "Application", "Projection", "Control" })
            {
                ((RadioButton)frameSettings.FindName(tab + "SettingsTab")).IsChecked = true;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(55));
                if (tab == "Application") VerifyPreferenceMenu(frameSettings, "floating");
                VerifyPairs(frameSettings, tab, "floating");
            }
            var version = vm.ClipboardSelectionVersion;
            vm.ClipboardMessage = "Copied";
            vm.VisualMessage = "Tracking";
            foreach (Window settings in new Window[] { window, frameSettings })
            {
                InteractionAssert(((TextBlock)settings.FindName("ImageTransferStatus")).Text == "Copied" &&
                    ((TextBlock)settings.FindName("VisualStatus")).Text == "Tracking", "Settings feedback is out of sync");
            }
            KeyboardCall(vm, "ResetClipboardTarget");
            vm.VisualMessage = "";
            InteractionAssert(vm.ClipboardSelectionVersion != version && vm.ClipboardMessage == "" &&
                ((TextBlock)frameSettings.FindName("ImageTransferStatus")).Visibility == Visibility.Collapsed,
                "Old device clipboard feedback survived a target reset");
            ((RadioButton)frameSettings.FindName("ApplicationSettingsTab")).IsChecked = true;
            frameSettings.UpdateLayout();
            VerifySettingsWheel((ScrollViewer)frameSettings.FindName("ApplicationSettingsScrollViewer"));
            var colorPicker = (ComboBox)frameSettings.FindName("FrameColorComboBox");
            VerifyColorSpacing(colorPicker);
            InteractionAssert(colorPicker.IsVisible && ((CheckBox)frameSettings.FindName("PhoneFrameCheckBox")).IsVisible,
                "The standalone Application page must show the independent frame and color settings.");
            var frameBlockedPath = Path.Combine(Path.GetFullPath(output), "blocked-frame-settings-parent");
            File.WriteAllText(frameBlockedPath, "A file cannot hold settings.");
            app.IsUiPreviewMode = false;
            try
            {
                colorPicker.SelectedValue = "white";
                InteractionAssert(frameManager.SelectedFrameColor == "white" &&
                    store.Load().DeviceFrameColors[device.Udid] == "white" &&
                    (string?)Find<ComboBox>("ProjectionFrameColorComboBox").SelectedValue == "white" && !frameManager.HasAnyOpen,
                    "Floating color selection must persist and synchronize with main settings without opening a preview.");
                colorPicker.BringIntoView();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                SaveWindowRender(frameSettings, Path.Combine(output, "floating-frame-color.png"));
                SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(frameBlockedPath, "settings.json")));
                colorPicker.SelectedValue = "blue";
                InteractionAssert(frameManager.SelectedFrameColor == "white" && (string?)colorPicker.SelectedValue == "white" &&
                    ((TextBlock)frameSettings.FindName("FrameColorFeedback")).Visibility == Visibility.Visible,
                    "Failed color save must restore the displayed and active color with visible feedback.");
                SetKeyboardField(app, "_settingsStore", store);
                typeof(LocalizationService).GetMethod("ApplyLanguage", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null, ["en-US", false, true]);
                InteractionAssert(((DeviceFrameColorOption)colorPicker.SelectedItem).Label == "White" &&
                    ((TextBlock)frameSettings.FindName("PhoneFrameDescription")).Text.Contains("Manually selected body color"),
                    "Open floating settings must refresh color options and the description after a language change.");
                colorPicker.SelectedValue = "";
                InteractionAssert(frameManager.SelectedFrameColor == "" && !store.Load().DeviceFrameColors.ContainsKey(device.Udid) &&
                    !frameManager.HasAnyOpen && ((TextBlock)frameSettings.FindName("FrameColorFeedback")).Visibility == Visibility.Collapsed,
                    "Automatic color must remove the override and clear previous save feedback without opening a preview.");
            }
            finally
            {
                SetKeyboardField(app, "_settingsStore", store);
                app.IsUiPreviewMode = true;
                frameSettings.Close();
                typeof(LocalizationService).GetMethod("ApplyLanguage", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null, ["zh-CN", false, true]);
            }
            Console.WriteLine("PASS shared floating/main color selection, persistence, failure rollback and live language refresh.");


            Select("Control");
            var directionActions = Find<StackPanel>("MouseDirectionSettingsActions");
            var sensitivityActions = Find<StackPanel>("BluetoothSensitivitySettingsActions");
            var applyButton = FindVisualDescendants<Button>(directionActions).Single();
            var sensitivityButton = FindVisualDescendants<Button>(sensitivityActions).Single();
            InteractionAssert(FindVisualDescendants<StackPanel>(
                Find<ScrollViewer>("ControlSettingsScrollViewer")).Contains(directionActions) &&
                FindVisualDescendants<StackPanel>(
                Find<ScrollViewer>("ControlSettingsScrollViewer")).Contains(sensitivityActions),
                "Mouse settings actions must scroll within their individual settings groups.");
            var baselineMouse = vm.BluetoothMouseSensitivity;
            app.UpdateSettings.BluetoothMouseSensitivitySchema = 0;
            app.UpdateSettings.BluetoothMouseSettingsSchema = 0;
            app.UpdateSettings.BluetoothMouseDirectionSchema = 0;
            vm.BluetoothMouseSensitivity = baselineMouse == 123 ? 124 : 123;
            vm.BluetoothMouseReverseHorizontal = !app.UpdateSettings.BluetoothMouseReverseHorizontal;
            var blockedPath = Path.Combine(Path.GetFullPath(output), "blocked-settings-parent");
            File.WriteAllText(blockedPath, "An ordinary file cannot be a settings directory.");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blockedPath, "settings.json")));
            app.IsUiPreviewMode = false;
            try { applyButton.Command.Execute(null); }
            finally { app.IsUiPreviewMode = true; }
            InteractionAssert(vm.HasPendingBluetoothMouseSettings && vm.MouseSettingsStatus.Length > 0 &&
                vm.AppliedBluetoothMouseSensitivity == baselineMouse &&
                app.UpdateSettings.BluetoothMouseSensitivitySchema == 0 &&
                app.UpdateSettings.BluetoothMouseSettingsSchema == 0 &&
                app.UpdateSettings.BluetoothMouseDirectionSchema == 0,
                "Failed mouse save changed live input/schema settings or hid its retry/error state.");
            SetKeyboardField(app, "_settingsStore", store);
            app.IsUiPreviewMode = false;
            try { applyButton.Command.Execute(null); }
            finally { app.IsUiPreviewMode = true; }
            InteractionAssert(!vm.HasPendingMouseDirectionSettings && vm.HasPendingBluetoothSensitivitySettings &&
                vm.MouseDirectionSettingsStatus.Length == 0 && vm.SettingsStatus.Length == 0 &&
                store.Load().DeviceControlPreferences[device.Udid].MouseSensitivity == baselineMouse &&
                vm.AppliedBluetoothMouseSensitivity == baselineMouse &&
                store.Load().DeviceControlPreferences[device.Udid].ReverseHorizontal == vm.AppliedBluetoothMouseReverseHorizontal &&
                !applyButton.Command.CanExecute(null) && sensitivityButton.Command.CanExecute(null),
                "Applying direction settings also applied sensitivity or left the wrong group enabled.");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blockedPath, "settings.json")));
            app.IsUiPreviewMode = false;
            try { sensitivityButton.Command.Execute(null); }
            finally { app.IsUiPreviewMode = true; }
            InteractionAssert(vm.HasPendingBluetoothSensitivitySettings && !vm.HasPendingMouseDirectionSettings &&
                vm.BluetoothSensitivitySettingsStatus.Length > 0 && vm.MouseDirectionSettingsStatus.Length == 0 &&
                vm.AppliedBluetoothMouseSensitivity == baselineMouse &&
                app.UpdateSettings.BluetoothMouseDirectionSchema == 0 &&
                app.UpdateSettings.BluetoothMouseSensitivitySchema == 0,
                "Failed sensitivity save changed direction settings or lost its own retry/error state.");
            SetKeyboardField(app, "_settingsStore", store);
            app.IsUiPreviewMode = false;
            try { sensitivityButton.Command.Execute(null); }
            finally { app.IsUiPreviewMode = true; }
            InteractionAssert(!vm.HasPendingBluetoothMouseSettings && vm.MouseSettingsStatus.Length == 0 &&
                vm.BluetoothSensitivitySettingsStatus.Length == 0 &&
                store.Load().DeviceControlPreferences[device.Udid].MouseSensitivity == vm.AppliedBluetoothMouseSensitivity,
                "Sensitivity retry did not apply its own settings or clear its error.");
            Console.WriteLine("PASS inline direction/sensitivity actions, independent saves and failed-save rollback/retry.");
            TestSettingsPersistence(window, app, vm, device, store, blockedPath);
            Select("Projection");
            InteractionAssert(window.FindName("ApplyVideoSettingsButton") is null &&
                window.FindName("IndependentLayoutSaveButton") is null,
                "Picture and startup layout settings must not require redundant Apply/Save buttons.");
            var pictureViewport = Find<ScrollViewer>("ProjectionSettingsScrollViewer");
            var pictureTitle = FindVisualDescendants<TextBlock>(pictureViewport).Single(text =>
                text.Text == LocalizationService.Get("PictureSettingsTitle"));
            pictureTitle.BringIntoView();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            pictureViewport.ScrollToVerticalOffset(pictureViewport.VerticalOffset +
                pictureTitle.TranslatePoint(new Point(), pictureViewport).Y - 8);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            SaveWindowRender(window, Path.Combine(output, "picture-automatic-settings.png"));
            app.UpdateSettings.FileTransfer = FileTransferMethod.NekoDrop;
            KeyboardCall(window, "RefreshNekoDropSettings");
            vm.SelectedWirelessReceiverBackend = vm.WirelessReceiverBackends.First(o => o.Backend == WirelessReceiverBackend.Original);

            foreach (var culture in new[] { "zh-CN", "zh-TW", "zh-HK", "en-US", "ja-JP", "es-ES" })
            {
                typeof(LocalizationService).GetMethod("ApplyLanguage", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null, [culture, false, true]);
                foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
                {
                    Console.WriteLine($"Checking {culture}/{theme}.");
                    ApplyTheme(typeof(App).Assembly, theme);
                    InteractionAssert(Equals(Find<ComboBox>("ThemeComboBox").SelectedValue, theme.ToString()),
                        "The application page must track changes to the active theme.");
                    foreach (var category in new[] { "Application", "Projection", "Control" })
                    {
                        Select(category);
                        var viewport = Find<ScrollViewer>(category + "SettingsScrollViewer");
                        if (culture == "zh-CN" && category is "Application" or "Control")
                        {
                            viewport.ScrollToTop();
                            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                            SaveWindowRender(window, Path.Combine(output, $"top-{category}-{theme}.png"));
                            if (category == "Application") VerifyPreferenceMenu(window, theme.ToString());
                        }
                        TestSettingsScrollbarAlignment(window, viewport);
                        if (category == "Control")
                        {
                            var modes = FindVisualDescendants<ListBox>(viewport).Single(list =>
                                AutomationProperties.GetAutomationId(list) == "ControlInputModePicker");
                            var options = FindVisualDescendants<ListBoxItem>(modes).ToArray();
                            int rows = options.Select(item => item.TranslatePoint(default, modes).Y).Distinct().Count();
                            InteractionAssert(options.Length == 4 && rows is 1 or 2 && (culture != "zh-CN" || rows == 1) &&
                                options.All(item => item.ActualWidth > 0 && item.ActualHeight >= 38 &&
                                    item.TranslatePoint(default, modes).X + item.ActualWidth <= modes.ActualWidth + 1),
                                $"{culture}/{theme}: control mode labels are clipped or occupy too many rows.");
                        }
                        VerifyPairs(window, category, culture == "zh-CN" ? theme.ToString().ToLowerInvariant() : null);
                        var actionStyle = (Style)window.FindResource("SettingsActionButton");
                        foreach (var action in FindVisualDescendants<Button>(viewport).Where(button =>
                            ReferenceEquals(button.Style, actionStyle) && button.IsVisible && button.ActualWidth > 0))
                        {
                            var parent = (FrameworkElement)System.Windows.Media.VisualTreeHelper.GetParent(action);
                            var cellWidth = parent is Grid { ColumnDefinitions.Count: 2 } pair
                                ? pair.ColumnDefinitions[Grid.GetColumn(action)].ActualWidth : parent.ActualWidth;
                            InteractionAssert(Math.Abs(action.ActualWidth + action.Margin.Left + action.Margin.Right - cellWidth) <= 1.1 &&
                                action.ActualHeight >= 40,
                                $"{culture}/{theme}/{category}: settings action button does not fill its row or is too short: {action.Content}.");
                            if (System.Windows.Data.BindingOperations.GetBinding(action, Button.CommandProperty)?.Path.Path == "ApplyWirelessSettingsCommand")
                            {
                                var input = FindVisualDescendants<TextBox>(parent).Single(field =>
                                    AutomationProperties.GetAutomationId(field) == "WirelessReceiverNameTextBox");
                                var backend = FindVisualDescendants<ListBox>(viewport).Single(field =>
                                    AutomationProperties.GetAutomationId(field) == "WirelessBackendList");
                                var inputBounds = input.TransformToAncestor(viewport).TransformBounds(new Rect(input.RenderSize));
                                var backendBounds = backend.TransformToAncestor(viewport).TransformBounds(new Rect(backend.RenderSize));
                                var buttonBounds = action.TransformToAncestor(viewport).TransformBounds(new Rect(action.RenderSize));
                                InteractionAssert(backend.ActualWidth > 190 &&
                                    Math.Abs(input.ActualHeight - 40) <= 1 &&
                                    backendBounds.Bottom < inputBounds.Top && inputBounds.Bottom < buttonBounds.Top,
                                    "Wireless protocols must precede the receiver name and Apply.");
                            }
                        }
                        InteractionAssert(viewport.ViewportWidth > 240 && viewport.ScrollableWidth < 1,
                            $"Settings overflow horizontally: {culture}/{theme}/{category}.");
                        var header = Find<RadioButton>(category + "SettingsTab");
                        var texts = FindVisualDescendants<TextBlock>(header).ToArray();
                        InteractionAssert(texts.Length > 0 && texts.All(t => t.ActualHeight >= t.DesiredSize.Height - 1),
                            $"A category label is clipped: {culture}/{theme}/{category}.");
                        if (culture == "zh-CN")
                            SaveWindowRender(window, Path.Combine(output, $"settings-{category.ToLowerInvariant()}-{theme.ToString().ToLowerInvariant()}.png"));
                    }
                }
            }

            Select("Projection");
            vm.SelectedWirelessReceiverBackend = vm.WirelessReceiverBackends.First(o => o.Backend == WirelessReceiverBackend.UxPlay);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            var backendPicker = FindVisualDescendants<ListBox>(pictureViewport).Single(c =>
                c.IsVisible && AutomationProperties.GetAutomationId(c) == "WirelessBackendList");
            var nameField = FindVisualDescendants<TextBox>(pictureViewport).Single(c =>
                c.IsVisible && AutomationProperties.GetAutomationId(c) == "WirelessReceiverNameTextBox");
            InteractionAssert(nameField.ActualWidth > backendPicker.ActualWidth &&
                !FindVisualDescendants<TextBox>(pictureViewport).Any(c =>
                    c.IsVisible && AutomationProperties.GetAutomationId(c) == "WirelessRaopPortTextBox"),
                "UxPlay should hide the port and expand the receiver name.");
            vm.SelectedWirelessReceiverBackend = vm.WirelessReceiverBackends.First(o => o.Backend == WirelessReceiverBackend.Original);
            // Independent scroll viewers preserve position while the header stays outside them.
            Select("Application");
            window.Height = 520;
            window.UpdateLayout();
            var scroll = Find<ScrollViewer>("ApplicationSettingsScrollViewer");
            scroll.ScrollToEnd();
            window.UpdateLayout();
            var offset = scroll.VerticalOffset;
            Select("Control");
            Select("Application");
            InteractionAssert(Math.Abs(scroll.VerticalOffset - offset) < 1,
                "Switching categories lost its scroll position.");
            var headerBefore = Find<RadioButton>("ApplicationSettingsTab").TranslatePoint(new Point(), window);
            scroll.ScrollToHome();
            window.UpdateLayout();
            var headerAfter = Find<RadioButton>("ApplicationSettingsTab").TranslatePoint(new Point(), window);
            InteractionAssert(headerBefore == headerAfter, "The category header scrolled with settings.");

            foreach (var category in new[] { "Application", "Projection", "Control" })
            {
                Select(category);
                TestSettingsScrollbarAlignment(window, Find<ScrollViewer>(category + "SettingsScrollViewer"));
            }

            Console.WriteLine("PASS settings categories: exclusive pages, fallback, save/load/clone, reopen, picture shortcut, stable header, retained scroll and six languages in both themes.");
            return 0;
        }
        finally
        {
            app.IsUiPreviewMode = true;
            CloseWorkspaceTestWindow(window);
            app.RestoreUpdateSettings(original);
            app.Shutdown();
        }
    }

    // Opt-in desktop check. Only send input to the test window or its own popup.
    private static void VerifyPreferenceClicks(Window owner, string output)
    {
        var wasTopmost = owner.Topmost;
        owner.Topmost = true;
        owner.Activate();
        ((ScrollViewer)owner.FindName("ApplicationSettingsScrollViewer")).ScrollToTop();
        AdvanceDispatcher(TimeSpan.FromMilliseconds(400));
        InteractionAssert(WindowDragGetCursorPos(out var previous), "Cannot read pointer.");
        try
        {
            var check = (CheckBox)owner.FindName("HideInterfaceDescriptionsCheckBox");
            var original = check.IsChecked;
            var handle = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
            MappingSetForeground(handle);
            _ = WorkspaceSetWindowPos(handle, (nint)(-1), 0, 0, 0, 0, 0x0013);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(240));
            var ring = (Border)check.Template.FindName("SwitchFocus", check);
            Click(check, .2);
            InteractionAssert(check.IsChecked != original && !ring.IsVisible &&
                !IPhoneMirror.UI.Controls.KeyboardFocusCue.GetVisible(check),
                "A mouse click must toggle the switch without leaving a focus frame.");
            Click(check, .2);
            InteractionAssert(check.IsChecked == original && !ring.IsVisible, "A repeat click left a focus frame.");
            var mode = (ComboBox)owner.FindName("ApplicationDisplayModeComboBox");
            mode.Focus();
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(mode), Environment.TickCount, Key.Tab) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            if (!check.IsKeyboardFocused) check.Focus();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(check.IsKeyboardFocused && ring.IsVisible && ring.ActualWidth < 50 &&
                ring.ActualWidth < check.ActualWidth / 2,
                $"Expected only switch focus, focused={check.IsKeyboardFocused}, ring={ring.IsVisible}, size={ring.RenderSize}.");
            SaveWindowRender(owner, Path.Combine(output, $"switch-keyboard-{owner.GetType().Name}.png"));
            Click(check, .2);
            InteractionAssert(!ring.IsVisible, "Clicking the keyboard-focused switch did not clear its ring.");
            Click(check, .2);
            Console.WriteLine($"PASS {owner.GetType().Name} pointer / keyboard / pointer focus transitions.");
            foreach (var name in new[] { "LanguageComboBox", "ThemeComboBox", "ApplicationDisplayModeComboBox" })
            {
                var box = (ComboBox)owner.FindName(name);
                foreach (var fraction in new[] { 0.12, 0.75, 0.94 })
                {
                    Click(box, fraction);
                    InteractionAssert(box.IsDropDownOpen, $"{name} did not open at {fraction}.");
                    var item = name == "ThemeComboBox" && fraction != 0.94 && owner is MainWindow
                        ? (ComboBoxItem)box.Items[box.SelectedIndex == 2 ? 1 : 2]
                        : (ComboBoxItem)box.SelectedItem;
                    Click(item, 0.5);
                    InteractionAssert(Equals(box.SelectedItem, item), $"{name} did not select the clicked item.");
                    InteractionAssert(!box.IsDropDownOpen, $"{name} did not close on selection.");
                    var row = (Border)box.Template.FindName("Row", box);
                    InteractionAssert(row.BorderThickness == new Thickness(0), $"{name} retained a pointer focus border.");
                }
                if (name == "LanguageComboBox")
                    SaveWindowRender(owner, Path.Combine(output, $"language-selected-{owner.GetType().Name}.png"));
                Console.WriteLine($"PASS {owner.GetType().Name} {name} label, value, arrow and item clicks.");
            }
        }
        finally
        {
            owner.Topmost = wasTopmost;
            MappingSetCursorPos(previous.X, previous.Y);
        }

        static void Click(FrameworkElement target, double fraction)
        {
            AdvanceDispatcher(TimeSpan.FromMilliseconds(90));
            var hwnd = ((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(target)).Handle;
            var point = target.PointToScreen(new Point(target.ActualWidth * fraction, target.ActualHeight / 2));
            var hit = new MappingInputPoint((int)point.X, (int)point.Y);
            // Transparent popups can receive their first paint after the open event.
            for (int attempt = 0; attempt < 30 && MappingWindowFromPoint(hit) != hwnd; attempt++)
                AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            InteractionAssert(MappingWindowFromPoint(hit) == hwnd && MappingSetCursorPos(hit.X, hit.Y),
                $"Occluded {target} at {hit} size={target.RenderSize}, expected {hwnd}, got {MappingWindowFromPoint(hit)} {System.Windows.Interop.HwndSource.FromHwnd(MappingWindowFromPoint(hit))?.RootVisual?.GetType()}.");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(75));
            InteractionAssert(WindowDragGetCursorPos(out var current) && current.X == hit.X && current.Y == hit.Y &&
                MappingWindowFromPoint(hit) == hwnd, "Pointer moved outside test target.");
            MappingMouseEvent(2, 0, 0, 0, 0);
            MappingMouseEvent(4, 0, 0, 0, 0);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(160));
        }
    }

    private static void VerifySettingsWheel(ScrollViewer page)
    {
        static MouseWheelEventArgs Wheel(int delta) => new(Mouse.PrimaryDevice, Environment.TickCount, delta)
            { RoutedEvent = Mouse.PreviewMouseWheelEvent };

        var boxes = FindVisualDescendants<ComboBox>(page).Where(box => box.IsVisible && box.IsEnabled).ToArray();
        InteractionAssert(boxes.Length > 0, $"No selectors on {page.Name}.");
        var offset = page.VerticalOffset;
        if (boxes.FirstOrDefault(box => box.Name == "LanguageComboBox") is { } language)
        {
            language.Focus();
            language.IsDropDownOpen = true;
            try
            {
                var wheel = Wheel(-120);
                language.RaiseEvent(wheel);
                InteractionAssert(language.IsDropDownOpen && !wheel.Handled,
                    "An open dropdown must receive its own wheel input.");
            }
            finally { language.IsDropDownOpen = false; }
        }
        page.ScrollToHome();
        page.UpdateLayout();
        foreach (var box in boxes)
        {
            var selected = box.SelectedIndex;
            foreach (var delta in new[] { -120, 120 })
            {
                var wheel = Wheel(delta);
                box.RaiseEvent(wheel);
                page.UpdateLayout();
                InteractionAssert(wheel.Handled && box.SelectedIndex == selected,
                    $"Wheel input reached a closed selector on {page.Name}.");
                if (page.ScrollableHeight > 0 && SystemParameters.WheelScrollLines != 0)
                    InteractionAssert(delta < 0 ? page.VerticalOffset > 0 : page.VerticalOffset == 0,
                        $"Wheel over a selector did not scroll {page.Name}.");
            }
        }
        page.ScrollToVerticalOffset(offset);
        page.UpdateLayout();
        Console.WriteLine($"PASS {page.Name} wheel routing for {boxes.Length} selectors.");
    }

    private static void TestIndependentWindowSettings(MainWindow window, App app, MainViewModel vm,
        DeviceViewModel device, UpdateSettingsStore store)
    {
        T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var priorPreviewMode = app.IsUiPreviewMode;
        app.IsUiPreviewMode = false;
        try
        {
            KeyboardCall(window, "RefreshIndependentWindowLayoutEditor");
            var mode = Find<ComboBox>("IndependentLayoutModeSelector");
            mode.SelectedItem = mode.Items.OfType<ComboBoxItem>()
                .Single(item => Equals(item.Tag, IndependentWindowLayoutMode.Custom));
            var fields = Find<StackPanel>("IndependentLayoutCustomFields");
            InteractionAssert(fields.IsEnabled && fields.Visibility == Visibility.Visible,
                "Selecting a phone must enable its startup layout fields.");
            Find<TextBox>("IndependentLayoutX").Text = "-1200";
            Find<TextBox>("IndependentLayoutY").Text = "180";
            var customY = Find<TextBox>("IndependentLayoutY");
            customY.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, Environment.TickCount, customY, mode)
                { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
            var expected = new IndependentWindowLayout(-1200, 180);
            var saved = store.Load();
            var clone = app.UpdateSettings.Clone();
            InteractionAssert(saved.IndependentWindowStartupMode == IndependentWindowLayoutMode.Custom &&
                clone.IndependentWindowStartupMode == IndependentWindowLayoutMode.Custom &&
                saved.IndependentWindowLayoutHistoryByDevice.GetValueOrDefault(device.Udid.ToUpperInvariant())
                    is { AutoFix: null } history && history.CustomLayout == expected &&
                clone.IndependentWindowLayoutHistoryByDevice.GetValueOrDefault(device.Udid)?.CustomLayout == expected,
                "Layout values or case-insensitive per-device lookups did not survive save/load/clone.");
            mode.BringIntoView();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            var layoutViewport = Find<ScrollViewer>("ProjectionSettingsScrollViewer");
            layoutViewport.ScrollToVerticalOffset(layoutViewport.VerticalOffset +
                mode.TranslatePoint(new Point(), layoutViewport).Y - 70);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            SaveWindowRender(window, Path.Combine(Path.GetDirectoryName(
                Path.GetFullPath((string)KeyboardField(store, "_path")))!, "layout-automatic-save.png"));
            Find<TextBox>("IndependentLayoutWidth").Text = "500";
            var customWidth = Find<TextBox>("IndependentLayoutWidth");
            customWidth.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, Environment.TickCount, customWidth, mode)
                { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
            InteractionAssert(Find<TextBlock>("IndependentLayoutStatus").Text == LocalizationService.Get("IndependentWindowLayoutInvalid") &&
                store.Load().IndependentWindowLayoutHistoryByDevice.GetValueOrDefault(device.Udid)?.CustomLayout == expected,
                "An incomplete width/height pair changed the saved layout.");
            SetKeyboardField(vm, "_selectedDevice", DeviceViewModel.CreateMediaCast());
            KeyboardCall(window, "RefreshIndependentWindowLayoutEditor");
            InteractionAssert(mode.IsEnabled && Equals(mode.SelectedValue, IndependentWindowLayoutMode.Custom) &&
                !Find<StackPanel>("IndependentLayoutCustomFields").IsEnabled &&
                Find<TextBox>("IndependentLayoutX").Text.Length == 0, "The device layout leaked to another source.");
            SetKeyboardField(vm, "_selectedDevice", device);
            KeyboardCall(window, "RefreshIndependentWindowLayoutEditor");
            InteractionAssert(Find<TextBox>("IndependentLayoutX").Text == "-1200", "Switching back lost the saved layout.");

            InteractionAssert(window.FindName("PreviewHotkeysAllow") is null && window.FindName("PreviewHotkeysBlock") is null,
                "The Windows hotkey lists must only appear in the shortcut editor.");
        }
        finally
        {
            SetKeyboardField(vm, "_selectedDevice", device);
            app.IsUiPreviewMode = priorPreviewMode;
        }
    }
}
