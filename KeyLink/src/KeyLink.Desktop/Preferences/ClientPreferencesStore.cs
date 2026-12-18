using System.Text.Json;
using KeyLink.Desktop.Collaboration.Clipboard;
using KeyLink.Desktop.Collaboration.Input;
using KeyLink.Desktop.Collaboration.Topology;
using KeyLink.Desktop.Platform.Screenshots;
using KeyLink.Network;
using KeyLink.Topology;

namespace KeyLink.Desktop.Preferences;

internal sealed class ClientPreferences
{
    public string? Theme { get; set; }
    public bool ClipboardEnabled { get; set; }
    public ClipboardTypes ClipboardTypes { get; set; } = ClipboardTypes.All;
    public CrossingPositionMode CrossingPosition { get; set; } = CrossingPositionMode.Coordinates;
    public ScreenshotShortcut ScreenshotShortcut { get; set; } = ScreenshotShortcut.AltQ;
    public Dictionary<Guid, ScreenSide> InputSides { get; init; } = [];
    public Dictionary<Guid, SharedPlacement> ScreenPlacements { get; init; } = [];
    public DiscoverySubnet[] DiscoverySubnets { get; set; } = [];
}

internal sealed class ClientPreferencesStore(string path)
{
    internal ClientPreferences Read(out bool failed)
    {
        var settings = new ClientPreferences();
        failed = false;
        try
        {
            if (!File.Exists(path)) return settings;
            using var preferences = JsonDocument.Parse(File.ReadAllText(path));
            if (preferences.RootElement.TryGetProperty("theme", out var theme) && theme.ValueKind == JsonValueKind.String)
                settings.Theme = theme.GetString();
            if (preferences.RootElement.TryGetProperty("clipboardEnabled", out var clipboard))
                settings.ClipboardEnabled = clipboard.ValueKind == JsonValueKind.True;
            if (preferences.RootElement.TryGetProperty("clipboardTypes", out var types)
                && types.ValueKind == JsonValueKind.Number && types.TryGetUInt32(out uint mask))
                settings.ClipboardTypes = (ClipboardTypes)mask & ClipboardTypes.All;
            if (preferences.RootElement.TryGetProperty("crossingPosition", out var position)
                && position.ValueKind == JsonValueKind.String
                && Enum.TryParse<CrossingPositionMode>(position.GetString(), out var mode) && Enum.IsDefined(mode))
                settings.CrossingPosition = mode;
            if (preferences.RootElement.TryGetProperty("screenshotShortcut", out var shortcut)
                && shortcut.ValueKind == JsonValueKind.String
                && Enum.TryParse<ScreenshotShortcut>(shortcut.GetString(), out var key) && Enum.IsDefined(key))
                settings.ScreenshotShortcut = key;
            if (preferences.RootElement.TryGetProperty("inputSides", out var sides) && sides.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in sides.EnumerateObject())
                    if (Guid.TryParse(property.Name, out var id) && property.Value.ValueKind == JsonValueKind.String
                        && Enum.TryParse<ScreenSide>(property.Value.GetString(), out var side) && Enum.IsDefined(side))
                        settings.InputSides[id] = side;
            }
            if (preferences.RootElement.TryGetProperty("screenPlacements", out var placements) && placements.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in placements.EnumerateObject())
                    if (Guid.TryParse(property.Name, out var id) && property.Value.ValueKind == JsonValueKind.Object
                        && property.Value.Deserialize<SharedPlacement>() is { Revision: > 0 and <= long.MaxValue } placement
                        && SharedPlacement.ValidCoordinate(placement.X) && SharedPlacement.ValidCoordinate(placement.Y))
                        settings.ScreenPlacements[id] = placement;
            }
            if (preferences.RootElement.TryGetProperty("discoverySubnets", out var subnets) && subnets.ValueKind == JsonValueKind.Array)
            {
                var loaded = new List<DiscoverySubnet>();
                foreach (var entry in subnets.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String || !DiscoverySubnet.TryParse(entry.GetString(), out var subnet)
                        || loaded.Contains(subnet)) continue;
                    if (DiscoverySubnet.CountHosts([.. loaded, subnet]) > DiscoverySubnet.MaxHosts) continue;
                    loaded.Add(subnet);
                    if (loaded.Count == DiscoverySubnet.MaxSubnets) break;
                }
                settings.DiscoverySubnets = loaded.ToArray();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            failed = true;
        }
        return settings;
    }

    internal bool TryWrite(ClientPreferences settings)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                theme = settings.Theme,
                clipboardEnabled = settings.ClipboardEnabled,
                clipboardTypes = (uint)settings.ClipboardTypes,
                crossingPosition = settings.CrossingPosition.ToString(),
                screenshotShortcut = settings.ScreenshotShortcut.ToString(),
                inputSides = settings.InputSides.ToDictionary(item => item.Key, item => item.Value.ToString()),
                screenPlacements = settings.ScreenPlacements,
                discoverySubnets = settings.DiscoverySubnets.Select(subnet => subnet.Cidr).ToArray()
            }));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}
