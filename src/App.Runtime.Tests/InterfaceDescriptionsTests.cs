using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static DlssCompatibility VerifyDlssProbeRetry(string output)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "probe-" + Guid.NewGuid().ToString("N"))).FullName;
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("version.dll").Open();
            entry.WriteByte(1);
        }
        var bytes = buffer.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var package = Path.Combine(root, digest + ".zip");
        File.WriteAllBytes(package, bytes);
        File.WriteAllBytes(Path.Combine(root, digest + ".enabled"), []);
        var loads = 0;
        DlssCompatibility Create() => new(root, digest, bytes.Length, ["version.dll"],
            _ => { ++loads; return (IntPtr)1; }, useProcessGlobalLoaded: false);
        var component = Create();
        using var first = component.BeginStartupLoad();
        first!.Complete("cancelled");
        using var retry = component.BeginStartupLoad();
        InteractionAssert(retry?.Stage == DlssCompatibility.StageProbing && loads == 1,
            "Retry must guard capability probing without loading the proxy twice.");
        InteractionAssert(!Create().RecoveredFromIncompleteInit, "A live probe was mistaken for a crash.");
        // Simulate process exit by releasing the test handles without clearing the marker.
        ((FileStream)KeyboardField(retry!, "_lockStream")).Dispose();
        ((FileStream)KeyboardField(component, "_instanceSessionLock")).Dispose();
        var recovered = Create();
        InteractionAssert(recovered.RecoveredFromIncompleteInit && !recovered.Enabled &&
            recovered.LastIncompleteStage == DlssCompatibility.StageProbing &&
            recovered.BeginStartupLoad() is null && loads == 1 && File.ReadAllBytes(package).SequenceEqual(bytes),
            "An interrupted retry must revoke consent and preserve the original archive.");
        return recovered;
    }

    private static FrameworkElement GpuCompatibilityPanel(FrameworkElement surface)
    {
        var gpu = (FrameworkElement)surface.FindName("InterpolationSettings");
        var panel = (FrameworkElement)gpu.FindName("DlssCompatibilityPanel");
        InteractionAssert(panel is not null && surface.FindName("DlssCompatibilityPanel") is null,
            "Multi-frame compatibility must be part of GPU interpolation, not a second settings card.");
        return panel!;
    }

    private static void VerifyDlssCompatibilitySettings(MainViewModel vm, Window owner, Window projection, string output)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "mfg-" + Guid.NewGuid().ToString("N"))).FullName;
        var fixture = new DlssCompatibility(root);
        var selected = vm.SelectedDevice;
        var original = KeyboardField(vm, "_mfg");
        InteractionAssert(KeyboardField(DlssCompatibility.Default, "_files") is string[] { Length: 5 },
            "The production singleton must initialize its archive file list.");
        var previousStatus = KeyboardField(vm, "_mfgStatusKey");
        void SelectDevice(DeviceViewModel? device)
        {
            SetKeyboardField(vm, "_selectedDevice", device);
            foreach (var name in new[] { "SelectedDevice", "CanChangeDecoderPipeline", "InterpolationEnabled", "VideoSettingsVisibility" })
                KeyboardCall(vm, "OnPropertyChanged", name);
            DrainDispatcher();
        }
        try
        {
            SetKeyboardField(vm, "_mfg", fixture);
            SelectDevice(null);
            var invalid = Path.Combine(root, "invalid.zip");
            File.WriteAllText(invalid, "not a supported package");
            WaitReviewTask(owner.Dispatcher.InvokeAsync(() => vm.ImportMfgAsync(invalid)).Task.Unwrap());
            InteractionAssert(!fixture.Installed && !fixture.Enabled && vm.CanImportMfg && !vm.CanToggleMfg &&
                vm.MfgStatus == (string)owner.FindResource("MfgInvalid"), "An invalid import changed compatibility state.");

            // Simulate an existing package without executing a third-party DLL.
            var package = (string)KeyboardField(fixture, "Package");
            foreach (var surface in new[] { owner, projection })
            {
                File.Copy(invalid, package);
                vm.ToggleMfg(true);
                fixture.LoadIfEnabled(); // Enabling must not attempt to load until the next startup.
                try
                {
                    new DlssCompatibility(root).LoadIfEnabled();
                    throw new InvalidOperationException("Startup accepted a damaged compatibility package.");
                }
                catch (InvalidDataException) { }
                File.Delete(package);
                KeyboardCall(vm, "NotifyMfg");
                DrainDispatcher();
                var panel = GpuCompatibilityPanel(surface);
                var toggle = (Button)panel.FindName("MfgToggle");
                var status = (TextBlock)panel.FindName("MfgStatus");
                var description = (TextBlock)panel.FindName("MfgMultiplierDescription");
                InteractionAssert(!vm.InterpolationEnabled && fixture.Enabled && toggle.IsVisible && toggle.IsEnabled &&
                    Equals(toggle.Content, owner.FindResource("MfgDisable")),
                    "Disabling compatibility must remain available without a device, interpolation or package.");
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DrainDispatcher();
                InteractionAssert(!fixture.Enabled && vm.CanImportMfg && !vm.CanToggleMfg &&
                    status.IsVisible && status.Text == (string)owner.FindResource("MfgRestart") &&
                    description.Visibility == Visibility.Collapsed && description.Text.Length == 0,
                    "Disabling compatibility must clear consent and retain the restart action.");
            }
            SetKeyboardField(vm, "_mfg", VerifyDlssProbeRetry(output));
            SetKeyboardField(vm, "_mfgStatusKey", null!);
            KeyboardCall(vm, "NotifyMfg");
            DrainDispatcher();
            foreach (var surface in new[] { owner, projection })
            {
                var panel = GpuCompatibilityPanel(surface);
                var status = (TextBlock)panel.FindName("MfgStatus");
                InteractionAssert(status.IsVisible && status.Text == (string)owner.FindResource("MfgRecovered")
                    && vm.CanToggleMfg && vm.CanImportMfg, "Recovery status and actions must remain visible.");
            }
            Console.WriteLine("PASS DLSS import, restart boundary, disable and interrupted probe retry in both windows.");
        }
        finally
        {
            SetKeyboardField(vm, "_mfg", original);
            SetKeyboardField(vm, "_mfgStatusKey", previousStatus);
            KeyboardCall(vm, "NotifyMfg");
            SelectDevice(selected);
        }
    }

    private static int RunInterfaceDescriptionsTests(string output)
    {
        Directory.CreateDirectory(output);
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var store = new UpdateSettingsStore(Path.Combine(Path.GetFullPath(output), "settings.json"));
        SetKeyboardField(app, "_settingsStore", store);
        var owner = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        AboutWindow? about = null;
        ShortcutSettingsWindow? shortcuts = null;
        DeveloperToolsWindow? developer = null;
        ProjectionSettingsWindow? projection = null;
        WindowStyleSettingsWindow? windowStyle = null;
        ComponentDownloadWindow? component = null;
        FirstRunSetupWindow? guide = null;
        MediaOutputSettingsWindow? outputWindow = null;
        try
        {
            var vm = (MainViewModel)KeyboardField(owner, "_viewModel");
            var guideStore = new FirstRunSetupStore(Path.Combine(Path.GetFullPath(output), "guide.json"));
            guideStore.Save(new() { Disposition = SetupDisposition.InProgress, Step = SetupStep.SupportAuthor });
            guide = new FirstRunSetupWindow(vm, guideStore, previewOnly: true) { Owner = owner };
            guide.Show();
            var check = (CheckBox)owner.FindName("HideInterfaceDescriptionsCheckBox");
            about = new AboutWindow(app, vm) { Owner = owner };
            shortcuts = new ShortcutSettingsWindow(new Dictionary<BluetoothShortcutAction, KeyboardShortcut>(), _ => null)
                { Owner = owner };
            developer = new DeveloperToolsWindow(owner) { Owner = owner };
            projection = new ProjectionSettingsWindow(vm,
                () => Task.CompletedTask, () => Task.CompletedTask,
                () => Task.CompletedTask, () => Task.CompletedTask, () => { }, previewOnly: true)
                { Owner = owner };
            windowStyle = new WindowStyleSettingsWindow(1, _ => true, false, _ => true,
                applyPhoneFrame: _ => true) { Owner = owner };
            component = new ComponentDownloadWindow(previewOnly: true) { Owner = owner };
            var cameraStatus = (string)app.FindResource("VirtualCameraWaitingForSource");
            SetKeyboardField(vm, "_virtualCameraStatusText", cameraStatus);
            outputWindow = new MediaOutputSettingsWindow(vm, previewOnly: true) { Owner = owner };
            var mapping = new KeyboardMappingWindow(new(), _ => null, _ => null, _ => null, () => { }, () => "") { Owner = owner };
            var swipe = new KeyboardMappingEntry { Key = new MappedKey(0x41, 0x1E, false), Action = MappedTouchAction.Swipe };
            var editor = new KeyboardMappingEditorWindow(swipe, [], _ => null, _ => null, () => { }, (_, _) => null) { Owner = owner };
            var workflow = new OcrWorkflowWindow(() => null) { Owner = owner };
            var transfer = new TransferWindow(output) { Owner = owner };
            var profiles = new IpaSigningProfilesWindow(new IpaSigningProfileStore(Path.Combine(output, "profiles.bin")), [], null)
                { Owner = owner };
            about.Show(); shortcuts.Show(); developer.Show();
            projection.Show(); windowStyle.Show(); component.Show(); outputWindow.Show();
            // Shared templates are instantiated on the first visit to each page.
            ((RadioButton)projection.FindName("ControlSettingsTab")).IsChecked = true;
            DrainDispatcher(); projection.UpdateLayout();
            ((RadioButton)projection.FindName("ApplicationSettingsTab")).IsChecked = true;
            DrainDispatcher(); projection.UpdateLayout();
            ((RadioButton)projection.FindName("ProjectionSettingsTab")).IsChecked = true;
            DrainDispatcher(); projection.UpdateLayout();
            ((TabItem)outputWindow.FindName("CameraTab")).IsSelected = true;
            var gesturePickers = FindVisualDescendants<ComboBox>(shortcuts!).Where(box =>
                box.DataContext is ShortcutBindingRow { IsTouch: true }).ToArray();
            var two = gesturePickers.Single(box => ((ShortcutBindingRow)box.DataContext).Action == BluetoothShortcutAction.TwoFingerTouch);
            var three = gesturePickers.Single(box => ((ShortcutBindingRow)box.DataContext).Action == BluetoothShortcutAction.ThreeFingerTouch);
            InteractionAssert(two.SelectedIndex == 1 && three.SelectedIndex == 0 && two.Items.Count == 4,
                "The default gesture must be Shift + left click, with three fingers unassigned.");
            three.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
            DrainDispatcher();
            InteractionAssert(three.SelectedIndex == 0 && !string.IsNullOrEmpty(shortcuts.StatusText),
                "A conflicting shortcut must show an error and restore the previous selection.");
            three.SetCurrentValue(ComboBox.SelectedIndexProperty, 2);
            DrainDispatcher();
            InteractionAssert(((ShortcutBindingRow)three.DataContext).Shortcut == KeyboardShortcut.TouchShortcut(KeyboardShortcut.Control) &&
                string.IsNullOrEmpty(shortcuts.StatusText), "Choosing Ctrl + left click did not update the three-finger shortcut.");
            three.BringIntoView();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(200));
            SaveWindowRender(shortcuts, Path.Combine(output, "touch-shortcuts.png"));
            var proxyFeedback = (TextBlock)owner.FindName("NetworkProxyFeedback");
            proxyFeedback.Text = "Description visibility test error";
            proxyFeedback.Visibility = Visibility.Visible;
            var mainDescriptionKeys = new[] { "AppSubtitleConnectivity",
                "ProjectionSettingsDescription", "UsbProjectionPerDeviceHint", "WirelessResolutionHelp", "WirelessRaopPortHelp",
                "VideoPipelinePreferenceHelp", "MirroringAutoControlDescription", "ControlPromptDescription", "BackgroundPreviewInputDescription", "MappingDescription", "SettingsScopeMouseDirection", "BluetoothMouseDirectionHelp", "KeepUnlocked",
                "NetworkProxyAddressHelp", "NetworkProxyRestartHelp", "DeviceControlSettingsScope", "NekoDropUsage",
                "PreviewDeviceFrameColorHelp", "VideoSettingsAutomaticHelp", "IndependentWindowLayoutGlobalHelp",
                "UsbAutoMirroringDescription", "UsbAutoPreviewDescription", "UsbAutoVirtualCameraDescription", "UsbHealthDescription" };
            IEnumerable<TextBlock> DescriptionTexts(DependencyObject root)
            {
                var seen = new HashSet<DependencyObject>();
                var pending = new Stack<DependencyObject>();
                pending.Push(root);
                while (pending.TryPop(out var node))
                {
                    if (!seen.Add(node)) continue;
                    if (node is TextBlock text) yield return text;
                    foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>()) pending.Push(child);
                    if (node is System.Windows.Media.Visual)
                        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); index++)
                            pending.Push(System.Windows.Media.VisualTreeHelper.GetChild(node, index));
                }
            }
            void AssertResourceDescriptions(DependencyObject root, IEnumerable<string> keys, bool hidden)
            {
                var byText = DescriptionTexts(root).ToLookup(text => text.Text);
                foreach (var key in keys)
                {
                    var value = (string)app.FindResource(key);
                    var texts = byText[value].ToArray();
                    InteractionAssert(texts.Length > 0, $"Description not exercised: {key}.");
                    foreach (var text in texts)
                        InteractionAssert(text.Visibility == (hidden ? Visibility.Collapsed : Visibility.Visible),
                            $"{key}: description visibility does not follow the preference.");
                }
            }
            var names = new[] { "DeviceUnlockDescription", "ResolutionDescription", "FrameRateDescription", "PreviewRateDescription", "LatencyDescription", "AudioDescription", "ProjectionPhoneFrameDescription" };
            void AssertDescriptions(bool hidden)
            {
                DrainDispatcher(); owner.UpdateLayout();
                foreach (var name in names)
                {
                    var text = (TextBlock)owner.FindName(name);
                    InteractionAssert(text.Visibility == (hidden ? Visibility.Collapsed : Visibility.Visible),
                        $"{name}: incorrect visibility for HideInterfaceDescriptions={hidden}.");
                    if (hidden) InteractionAssert(text.DesiredSize.Height == 0, $"{name}: hidden description still reserves height.");
                }
                AssertResourceDescriptions(owner, mainDescriptionKeys, hidden);
                AssertResourceDescriptions(projection, ["MappingDescription"], hidden);
                foreach (var surface in new Window[] { owner, projection })
                    InteractionAssert(surface.FindName("OpenMarkersButton") == null &&
                        ((Button)surface.FindName("OpenKeyboardMappingButton")).Visibility == Visibility.Visible,
                        "The single keyboard mapping entry must remain available with descriptions hidden.");
                AssertResourceDescriptions(mapping, new[] { "GameHelp", "GameButtonHelp" }, hidden);
                AssertResourceDescriptions(editor, new[] { "WizardHintKey", "WizardCaptureNavigation" }, hidden);
                // Inactive wizard pages are detached from the resource tree until selected.
                InteractionAssert(editor.Wizard.Visit(MappingWizardStep.Parameters), "Could not open swipe parameters.");
                AssertResourceDescriptions(editor, new[] { "WizardSwipeTiming" }, hidden);
                InteractionAssert(editor.Wizard.Visit(MappingWizardStep.Key), "Could not return to key selection.");
                // StepHelp now follows the selected action and editor focus.
                AssertResourceDescriptions(workflow, new[] { "FlowHelp", "FlowRangeHint", "FlowLibraryEmptyHelp" }, hidden);
                AssertResourceDescriptions(transfer, new[] { "TransferHint" }, hidden);
                AssertResourceDescriptions(transfer, new[] { "LanHelp" }, hidden: false);
                AssertResourceDescriptions(profiles, new[] { "IpaProfilesIntro", "IpaBundleIdDefaultHint" }, hidden);
                AssertResourceDescriptions(profiles, new[] { "IpaApplePrivacy" }, hidden: false);
                AssertResourceDescriptions(guide!, new[] { "DonationWeChatScanHint", "DonationPayPalPurpose" }, hidden: false);
                InteractionAssert(((TextBlock)guide!.FindName("Description")).IsVisible,
                    "The first-run guide must always show its step description.");
                foreach (var instruction in new[] { "WaitingUsbInstructions", "WaitingUsbTrust", "WaitingAirPlayInstructions", "WaitingAirPlaySelect" })
                    InteractionAssert(((TextBlock)owner.FindName(instruction)).Visibility == Visibility.Visible,
                        $"The preview connection instructions must be independent of the preference: {instruction}.");
                var dropDescription = (TextBlock)owner.FindName("FileDropBehaviorHint");
                InteractionAssert(dropDescription.Visibility == (hidden ? Visibility.Collapsed : Visibility.Visible) &&
                    ((ComboBox)owner.FindName("FileDropBehaviorPicker")).Visibility == Visibility.Visible,
                    "The drop behavior selector must remain available when its description is hidden.");
                AssertResourceDescriptions(about!, new[] { "AboutSubtitle", "AboutDescription", "UpdateSettingsDescription", "DiagnosticsDescription", "AboutUpdateSaveHint", "DonationDescription" }, hidden);
                AssertResourceDescriptions(shortcuts!, new[] { "ShortcutSettingsDescription", "SettingShortcutsDescription", "ShortcutSettingsCaptureHint" }, hidden);
                InteractionAssert(two.Visibility == Visibility.Visible && three.Visibility == Visibility.Visible,
                    "Gesture pickers disappeared with help hidden.");
                var gestureHelp = DescriptionTexts(shortcuts!).Where(t => t.Text == (string)app.FindResource("TouchShortcutHint")).ToArray();
                InteractionAssert(gestureHelp.Length > 0 && gestureHelp.Count(t => t.Visibility == Visibility.Visible) == (hidden ? 0 : 1),
                    "Gesture help must appear only in the touch section when descriptions are enabled.");
                AssertResourceDescriptions(developer!, new[] { "DeveloperToolsSubtitle", "AutomationHelp", "DeveloperToolsWorkspaceHint", "DeveloperToolsWindowsHint", "DeveloperToolsParametersHint" }, hidden);
                developer!.UpdateLayout();
                var developerDescriptions = DescriptionTexts(developer).Where(text =>
                    System.Windows.Data.BindingOperations.GetBinding(text, TextBlock.TextProperty)?.Path?.Path ==
                        nameof(DeveloperSurfaceItem.Description)).ToArray();
                InteractionAssert(developerDescriptions.Length == developer.WorkspaceItems.Count + developer.WindowItems.Count,
                    "Developer workspace/window description templates were not instantiated by the fixture.");
                InteractionAssert(developerDescriptions.All(text => text.Visibility ==
                    (hidden ? Visibility.Collapsed : Visibility.Visible)),
                    "Developer workspace/window item descriptions did not follow the preference.");
                AssertResourceDescriptions(windowStyle!, new[] { "IndependentWindowPhoneFrameHelp" }, hidden);
                AssertResourceDescriptions(component!, new[] { "UxPlayDownloadDescription" }, hidden);
                AssertResourceDescriptions(projection!, new[] { "MirroringAutoControlDescription", "ControlPromptDescription", "BackgroundPreviewInputDescription", "UsbAutoMirroringDescription", "UsbAutoPreviewDescription",
                    "UsbAutoVirtualCameraDescription", "UsbHealthDescription" }, hidden);
                AssertResourceDescriptions(outputWindow!, new[] { "VirtualCameraUseHint" }, hidden);
                var visibleCameraStatus = (TextBlock)outputWindow!.FindName("VirtualCameraState");
                InteractionAssert(visibleCameraStatus.IsVisible && visibleCameraStatus.Text == cameraStatus,
                    "Hiding output descriptions must retain the virtual camera waiting status.");
                foreach (var surface in new DependencyObject[] { owner, projection! })
                {
                    AssertResourceDescriptions(surface, new[] { "IndependentWindowLayoutPresetHelp" }, hidden);
                    var pageRoot = (FrameworkElement)surface;
                    var mfg = GpuCompatibilityPanel(pageRoot);
                    AssertResourceDescriptions(mfg, new[] { "MfgLicenseHelp", "MfgMultiplierDescription" }, hidden);
                    AssertResourceDescriptions(mfg, new[] { "MfgTitle", "MfgLoaded" }, hidden: false);
                    var multiplier = (TextBlock)mfg.FindName("MfgMultiplierDescription");
                    InteractionAssert(!hidden || multiplier.DesiredSize.Height == 0,
                        "Hidden multiplier help must not reserve space.");
                    InteractionAssert(((Button)pageRoot.FindName("IndependentLayoutSaveCurrentButton")).Visibility == Visibility.Visible,
                        "Hiding descriptions hid the preset control.");
                    var settings = (FrameworkElement)((FrameworkElement)surface).FindName("InterpolationSettings");
                    var interpolationToggle = (CheckBox)settings.FindName("EnableInterpolation");
                    var options = (StackPanel)settings.FindName("InterpolationOptions");
                    var binding = interpolationToggle.GetBindingExpression(CheckBox.IsCheckedProperty)!.ParentBinding;
                    interpolationToggle.ClearValue(CheckBox.IsCheckedProperty);
                    interpolationToggle.IsChecked = false;
                    settings.UpdateLayout();
                    InteractionAssert(options.Visibility == Visibility.Collapsed && options.DesiredSize.Height == 0,
                        "Disabled interpolation must leave no space for options.");
                    InteractionAssert(mfg.Visibility == Visibility.Visible && mfg.IsEnabled,
                        "The global compatibility controls must stay accessible with interpolation off.");
                    interpolationToggle.IsChecked = true;
                    settings.UpdateLayout();
                    InteractionAssert(options.Visibility == Visibility.Visible && mfg.Visibility == Visibility.Visible,
                        "GPU options and compatibility controls must appear together.");
                    var download = (Button)settings.FindName("DownloadFrames");
                    var downloadHelp = (TextBlock)settings.FindName("DownloadDescription");
                    InteractionAssert(download.Visibility == Visibility.Visible &&
                        downloadHelp.Visibility == (hidden ? Visibility.Collapsed : Visibility.Visible) &&
                        (!hidden || downloadHelp.DesiredSize.Height == 0) &&
                        (FrameComponents.OfflineOnly
                            ? downloadHelp.Text.Contains(FrameComponents.Package.Name, StringComparison.Ordinal)
                            : downloadHelp.Text.Contains("MiB", StringComparison.Ordinal)),
                        "Both windows must retain the frame download action and collapse only its description.");
                    AssertResourceDescriptions(surface, new[] { "FrameInterpolationHelp", "InterpolationAutoHelp", "InterpolationCustomHelp" }, hidden);
                    AssertResourceDescriptions(surface, new[] { "FrameInterpolationLabel", "InterpolationTargetLabel", "InterpolationAdapterLabel", "InterpolationModeLabel" }, hidden: false);
                    interpolationToggle.SetBinding(CheckBox.IsCheckedProperty, binding);
                    var capabilities = (TextBlock)((FrameworkElement)surface).FindName("SelectedControlCapabilitiesText");
                    InteractionAssert(capabilities.Visibility == (hidden ? Visibility.Collapsed : Visibility.Visible) &&
                        (!hidden || capabilities.DesiredSize.Height == 0),
                        "The keyboard capability description must follow the preference in both settings windows.");
                    AssertResourceDescriptions(surface, new[] { "ControlInputTitle", "ControlInputBind" }, hidden: false);
                    AssertResourceDescriptions(surface, new[] { "FrameButtonsDescription", "WheelHelp", "BluetoothObsBluetoothRequirement",
                        "BluetoothObsInputHelp", $"BluetoothMode{vm.PointerMode}Hint" }, hidden);
                    AssertResourceDescriptions(surface, new[] { "FrameButtonsLabel", "WheelZoom", "BluetoothObsTitle", "BluetoothPointerModeTitle" }, hidden: false);
                    foreach (var (category, id) in new[]
                    {
                        ("Application", "UsbHealthMonitorButton"), ("Projection", "UsbAutoMirroringButton"),
                        ("Projection", "UsbAutoPreviewButton"), ("Projection", "UsbAutoVirtualCameraButton")
                    })
                    {
                        var page = (ScrollViewer)((FrameworkElement)surface).FindName(category + "SettingsScrollViewer");
                        var toggle = Visuals(page).OfType<CheckBox>().Single(item =>
                            System.Windows.Automation.AutomationProperties.GetAutomationId(item) == id);
                        InteractionAssert(toggle.Visibility == Visibility.Visible,
                            $"Hiding descriptions must keep {id} available under {category}.");
                    }
                }
                InteractionAssert(((TextBlock)projection!.FindName("PhoneFrameDescription")).Visibility ==
                    (hidden ? Visibility.Collapsed : Visibility.Visible),
                    "Projection settings phone-frame description did not follow the preference.");
                InteractionAssert(((FrameworkElement)owner.FindName("DetectionStatus")).Visibility == (hidden ? Visibility.Collapsed : Visibility.Visible),
                    "The driver header did not follow the description preference.");
                InteractionAssert(proxyFeedback.Visibility == Visibility.Visible,
                    "Hiding descriptions must not hide a settings error.");
                foreach (var key in new[] { "ApplicationModeLabel", "ThemeTitle", "LanguageToolTip", "MirroringAutoControlTitle", "NetworkProxyModeLabel", "NetworkProxyAddressLabel" })
                    foreach (var text in Visuals(owner).OfType<TextBlock>().Where(text => text.Text == (string)app.FindResource(key)))
                        InteractionAssert(text.Visibility == Visibility.Visible, $"A required field label was hidden: {key}.");
            }
            InteractionAssert(vm.HideInterfaceDescriptions && JsonSerializer.Deserialize<UpdateSettings>("{}")!.HideInterfaceDescriptions,
                "New/legacy settings must preserve the current compact appearance.");
            KeyboardCall(owner, "SetSettingsPanelVisible", true);
            ((RadioButton)owner.FindName("ControlSettingsTab")).IsChecked = true;
            DrainDispatcher(); owner.UpdateLayout();
            // The shared AirPlay form instantiates its template when the projection tab is first shown.
            ((RadioButton)owner.FindName("ProjectionSettingsTab")).IsChecked = true;
            DrainDispatcher(); owner.UpdateLayout();
            VerifyDlssCompatibilitySettings(vm, owner, projection, output);
            // Exercise the loaded state without loading the optional proxy in a UI test.
            SetKeyboardField(vm, "_mfgStatusKey", "MfgLoaded");
            KeyboardCall(vm, "NotifyMfg");
            ((RadioButton)owner.FindName("ApplicationSettingsTab")).IsChecked = true;
            foreach (var surface in new Window[] { owner, projection })
            {
                var layout = (ComboBox)surface.FindName("IndependentLayoutModeSelector");
                layout.SelectedValue = IndependentWindowLayoutMode.Custom;
                InteractionAssert(((TextBlock)surface.FindName("IndependentLayoutModeHelp")).Text.Length == 0,
                    "Custom layout retained an explanation for another mode.");
                layout.SelectedValue = IndependentWindowLayoutMode.Preset;
            }
            app.IsUiPreviewMode = false;
            owner.MinWidth = 600;
            check.IsChecked = false;
            foreach (var hidden in new[] { true, false })
            {
                check.IsChecked = hidden;
                owner.Width = 900;
                owner.UpdateLayout(); DrainDispatcher();
                InteractionAssert(((FrameworkElement)owner.FindName("WorkspaceSubtitle")).Visibility ==
                    (hidden ? Visibility.Collapsed : Visibility.Visible),
                    "Resizing must preserve the user's subtitle visibility preference.");
                owner.Width = 1724;
                owner.UpdateLayout(); DrainDispatcher();
                AssertDescriptions(hidden);
            }
            foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
            {
                ApplyTheme(typeof(App).Assembly, theme);
                foreach (var hidden in new[] { true, false, true })
                {
                    check.IsChecked = hidden;
                    AssertDescriptions(hidden);
                    InteractionAssert(store.Load().HideInterfaceDescriptions == hidden &&
                        app.UpdateSettings.Clone().HideInterfaceDescriptions == hidden,
                        "Description preference did not survive save/load or clone.");
                    SaveWindowRender(owner, Path.Combine(output, $"{theme}-{(hidden ? "hidden" : "visible")}.png"));
                }
            }
            check.IsChecked = false;
            KeyboardCall(owner, "ToggleFullScreen");
            KeyboardCall(owner, "ToggleFullScreen");
            AssertDescriptions(false);
            var blocked = Path.Combine(Path.GetFullPath(output), "blocked");
            File.WriteAllText(blocked, "not a directory");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blocked, "settings.json")));
            check.IsChecked = true;
            DrainDispatcher();
            InteractionAssert(!vm.HideInterfaceDescriptions && check.IsChecked == false && vm.ApplicationSettingsStatus.Length > 0,
                "Save failure did not restore the checkbox and report the error.");
            AssertDescriptions(false);
            SetKeyboardField(app, "_settingsStore", store);
            check.IsChecked = true;
            AssertDescriptions(true);
            InteractionAssert(vm.ApplicationSettingsStatus.Length == 0, "Successful retry did not clear the save error.");
            var values = Visuals(owner.FindName("StatisticsItems") as DependencyObject ?? owner)
                .OfType<TextBlock>().ToDictionary(t => t, System.Windows.Automation.AutomationProperties.GetAutomationId);
            TextBlock Value(string id) => values.Single(pair => pair.Value == id).Key;
            var metrics = new[] { Value("ResolutionValue"), Value("FrameRateValue"), Value("PreviewRateValue"), Value("LatencyValue"), Value("AudioValue") };
            InteractionAssert(metrics.All(metric => metric.Text == "—"), "Idle statistics must share the same placeholder.");
            var captureStatus = new NativeCaptureStatus
            {
                State = CaptureState.Streaming, Width = 1082, Height = 2340, Fps = 58.7,
                LatencyMs = 1.8, AudioSampleRate = 48000, AudioChannels = 2, Message = string.Empty,
            };
            KeyboardCall(vm, "ApplyCaptureStatus", captureStatus);
            KeyboardCall(vm, "UpdatePreviewRate", 117.4, 5U, 120U);
            owner.UpdateLayout();
            InteractionAssert(metrics.Select(metric => metric.Text).SequenceEqual(new[] { "1082×2340", $"{58.7:F1}", $"{117.4:F1}", $"{1.8:F1}", "48 · 2" }),
                "Active statistics must show values without repeating units.");
            SaveWindowRender(owner, Path.Combine(output, "statistics-active.png"));
            captureStatus.State = CaptureState.Stopped;
            KeyboardCall(vm, "ApplyCaptureStatus", captureStatus);
            owner.UpdateLayout();
            InteractionAssert(metrics.All(metric => metric.Text == "—"), "Stopped capture must not retain old statistics.");
            KeyboardCall(vm, "ResetPreviewState");
            owner.UpdateLayout();
            InteractionAssert(metrics.All(metric => metric.Text == "—"), "Stopping capture must reset all five statistics.");
            Console.WriteLine("PASS: all five statistics share the idle/reset placeholder and show unitless capture values.");
            Console.WriteLine("PASS: main/settings/child-window descriptions and driver header toggle live; labels retained; resize, legacy/clone/persistence, both themes, full screen and save-failure rollback/retry.");
            return 0;
        }
        finally
        {
            app.IsUiPreviewMode = true;
            if (guide is not null) { SetKeyboardField(guide, "_allowClose", true); guide.Close(); }
            outputWindow?.Close(); component?.Close(); windowStyle?.Close(); projection?.Close(); developer?.Close();
            shortcuts?.Close(); about?.Close(); CloseWorkspaceTestWindow(owner); app.Shutdown();
        }
    }
}
