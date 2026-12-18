using Avalonia.Media;

namespace KeyLink.Desktop.Views.Themes;

internal sealed class ClientTheme(
    string name, string page, string header, string sidebar, string surface, string line, string ink, string muted,
    string accent, string accentSoft, string danger = "#B42318")
{
    internal string Name { get; } = name;
    internal IBrush Page { get; } = Paint(page);
    internal IBrush Sidebar { get; } = Paint(sidebar);
    internal IBrush Surface { get; } = Paint(surface);
    internal IBrush Line { get; } = Paint(line);
    internal IBrush Ink { get; } = Paint(ink);
    internal IBrush Muted { get; } = Paint(muted);
    internal IBrush Accent { get; } = Paint(accent);
    internal IBrush AccentHover { get; } = Darken(accent, 0.86);
    internal IBrush AccentPressed { get; } = Darken(accent, 0.75);
    internal IBrush AccentSoft { get; } = Paint(accentSoft);
    internal IBrush SidebarInk => Ink;
    internal IBrush SidebarMuted => Muted;
    internal IBrush SidebarAccent => Accent;
    internal IBrush SidebarCard => Brushes.White;
    internal IBrush SidebarActive => AccentSoft;
    internal IBrush SidebarLine => Line;
    internal IBrush Header { get; } = Paint(header);
    internal IBrush Danger { get; } = Paint(danger);

    internal static readonly ClientTheme[] All =
    [
        new("白蓝", "#F2F5FA", "#E7EFFC", "#E9EEF6", "#F7F9FC", "#D6DEEA", "#152133", "#5D6D84", "#2563EB", "#EAF1FE", danger: "#B91C1C"),
        new("浅桃粉", "#FFF5F7", "#FCE5ED", "#FAE9F0", "#FFF9FB", "#ECD2DC", "#39232D", "#765161", "#AD3D68", "#FAE5ED"),
        new("琥珀", "#F7F3EC", "#F7EAD7", "#EFE7DA", "#FBF8F3", "#E2D6C4", "#2B231B", "#746758", "#B45309", "#FBF0E2"),
        new("薄荷", "#F0F7F5", "#DFF2EB", "#E2F0EB", "#F6FBF9", "#CFE4DD", "#142A25", "#4D6F65", "#0F766E", "#E6F5EF"),
        new("薰衣草", "#F5F1FC", "#EDE3F9", "#EEE5F9", "#FBF8FF", "#DDD0EF", "#2D2141", "#685680", "#733DB5", "#F0E6FA", danger: "#B91C1C"),
        new("砖红", "#F8F4EF", "#F8E7DD", "#F1E9E1", "#FCF8F4", "#E7D9CE", "#31231D", "#785F56", "#B4432F", "#F9EAE5")
    ];

    internal static ClientTheme FromPreference(string? name)
    {
        name = name switch { "墨绿" => "浅桃粉", "靛青" => "薰衣草", _ => name };
        return All.FirstOrDefault(theme => theme.Name == name) ?? All[0];
    }

    private static IBrush Paint(string hex) => SolidColorBrush.Parse(hex);

    private static IBrush Darken(string hex, double brightness)
    {
        var color = Color.Parse(hex);
        return new SolidColorBrush(Color.FromRgb(
            (byte)(color.R * brightness), (byte)(color.G * brightness), (byte)(color.B * brightness)));
    }
}
