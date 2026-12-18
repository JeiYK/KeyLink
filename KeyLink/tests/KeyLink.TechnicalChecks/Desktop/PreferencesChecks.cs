using KeyLink.Desktop.Collaboration.Clipboard;
using KeyLink.Desktop.Collaboration.Input;
using KeyLink.Desktop.Collaboration.Topology;
using KeyLink.Desktop.Platform.Screenshots;
using KeyLink.Desktop.Preferences;
using KeyLink.Topology;

internal static class PreferencesChecks
{
    internal static void Run()
    {
        string directory = Directory.CreateTempSubdirectory("keylink-preferences-check-").FullName;
        try
        {
            string path = Path.Combine(directory, "ui-preferences.json");
            var store = new ClientPreferencesStore(path);
            Guid peer = Guid.NewGuid();
            Guid editor = Guid.NewGuid();
            File.WriteAllText(path, $$"""
                {
                    "theme": "薰衣草",
                    "clipboardEnabled": true,
                    "clipboardTypes": 5,
                    "inputSides": { "{{peer:D}}": "Left" },
                    "screenPlacements": { "{{peer:D}}": { "X": -1920, "Y": 120, "Revision": 2, "Editor": "{{editor:D}}" } },
                    "discoverySubnets": ["192.168.2.0/24", "192.168.2.0/24", "invalid"]
                }
                """);
            var loaded = store.Read(out bool failed);
            Verify(loaded, failed);
            if (loaded.CrossingPosition != CrossingPositionMode.Coordinates)
                throw new InvalidOperationException("Existing preferences must default to coordinate-based crossing.");
            if (loaded.ScreenshotShortcut != ScreenshotShortcut.AltQ)
                throw new InvalidOperationException("Existing preferences must default to Alt/Option + Q.");
            loaded.CrossingPosition = CrossingPositionMode.Proportional;
            loaded.ScreenshotShortcut = ScreenshotShortcut.AltShiftQ;
            if (!store.TryWrite(loaded)) throw new InvalidOperationException("Existing preferences must be writable.");
            var roundTrip = store.Read(out failed);
            Verify(roundTrip, failed);
            if (roundTrip.CrossingPosition != CrossingPositionMode.Proportional)
                throw new InvalidOperationException("The selected crossing position mode must survive a restart.");
            if (roundTrip.ScreenshotShortcut != ScreenshotShortcut.AltShiftQ)
                throw new InvalidOperationException("The selected screenshot shortcut must survive a restart.");
            if (Directory.GetFiles(directory).Length != 1)
                throw new InvalidOperationException("Saving preferences must leave only the final JSON file.");

            void Verify(ClientPreferences preferences, bool readFailed)
            {
                if (readFailed || preferences.Theme != "薰衣草" || !preferences.ClipboardEnabled
                    || preferences.ClipboardTypes != (ClipboardTypes.Text | ClipboardTypes.Files)
                    || preferences.InputSides.GetValueOrDefault(peer) != ScreenSide.Left
                    || preferences.ScreenPlacements.GetValueOrDefault(peer) != new SharedPlacement(-1920, 120, 2, editor)
                    || !preferences.DiscoverySubnets.Select(subnet => subnet.Cidr).SequenceEqual(["192.168.2.0/24"]))
                    throw new InvalidOperationException("Stored theme, clipboard, layout and subnet preferences must stay compatible.");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }

        Console.WriteLine("PASS: existing desktop preferences, subnet filtering, and atomic save round trip.");
    }
}
