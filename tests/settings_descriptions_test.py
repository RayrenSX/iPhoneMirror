"""Catch missing description preferences in settings XAML without a Windows desktop."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


APP = Path(__file__).resolve().parents[1] / "src" / "App"
WPF = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
XAML = "{http://schemas.microsoft.com/winfx/2006/xaml}"
VISIBILITY = "{DynamicResource InterfaceDescriptionsVisibility}"
DESCRIPTION = re.compile(
    r"\{(?:(?:Static|Dynamic)Resource\s+|Binding\s+(?:Path\s*=\s*)?)"
    r"([\w.]*?(?:Description|Help|Hint|Scope|Usage|Capabilities|Subtitle|Intro|Instructions))(?=[\s,}])"
)
# These identify a pending change or explain a disabled control.
ACTION_REQUIRED = {
    "SettingsGroupPendingHint", "ApplicationModeVisibilityHint",
    "IndependentWindowClickThroughOpacityHint", "SettingsBluetoothModeLockedHint",
}


def follows_preference(block):
    visibility = block.get("Visibility")
    if visibility is not None:
        return visibility == VISIBILITY or "HideInterfaceDescriptions" in visibility
    styles = [block.get("Style", "")]
    styles.extend(s.get("BasedOn", "") for s in block.iter(WPF + "Style"))
    if any(re.fullmatch(r"\{(?:Static|Dynamic)Resource (?:SettingsDescription|InterfaceDescription)\}", s)
           for s in styles):
        return True
    return any(s.get("Property") == "Visibility" and s.get("Value") == VISIBILITY
               for s in block.iter(WPF + "Setter")) or any(
        "HideInterfaceDescriptions" in t.get("Binding", "") for t in block.iter(WPF + "DataTrigger"))


class SettingsDescriptionTests(unittest.TestCase):
    def test_shared_style_uses_live_visibility(self):
        style = ET.parse(APP / "App.xaml").find(f".//{WPF}Style[@{XAML}Key='SettingsDescription']")
        self.assertIsNotNone(style)
        visibility = style.find(f"{WPF}Setter[@Property='Visibility']")
        self.assertIsNotNone(visibility)
        self.assertEqual(visibility.get("Value"), VISIBILITY)

    def test_inline_settings_help_follows_preference(self):
        files = {APP / "MainWindow.xaml", APP / "Windows" / "KeyboardMappingWindow.xaml", *APP.rglob("*Settings*.xaml"),
                 *(APP / "Controls").glob("*Picker.xaml"), *(APP / "Markers").glob("*.xaml")}
        for path in sorted(files):
            if {"bin", "obj", "native"}.intersection(path.relative_to(APP).parts):
                continue
            for block in ET.parse(path).iter(WPF + "TextBlock"):
                texts = [block.get("Text", "")]
                texts.extend(s.get("Value", "") for s in block.iter(WPF + "Setter")
                             if s.get("Property") == "Text")
                for text in texts:
                    match = DESCRIPTION.match(text)
                    if match and match[1] not in ACTION_REQUIRED:
                        with self.subTest(file=path.relative_to(APP), text=text):
                            self.assertTrue(follows_preference(block),
                                            "Use SettingsDescription or InterfaceDescriptionsVisibility.")


if __name__ == "__main__":
    unittest.main()
