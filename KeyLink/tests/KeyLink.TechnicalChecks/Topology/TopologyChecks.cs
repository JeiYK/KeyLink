using KeyLink.Topology;

internal static class TopologyChecks
{
    public static void Run()
    {
        var left = new ScreenRect("left", -1280, -100, 1280, 900);
        var center = new ScreenRect("center", 0, 0, 1200, 900);
        var right = new ScreenRect("right", 1224, 300, 800, 700);
        ScreenRect[] displays = [right, left, center];
        Require(ScreenLayout.FindNeighbor(center, Edge.Right, 450, displays) == new ScreenEntry("right", 1224, 450),
            "Right edge must land on the adjacent screen and preserve the crossing height.");
        Require(ScreenLayout.FindNeighbor(center, Edge.Right, 100, displays) is null, "No neighbor outside overlap.");
        Require(ScreenLayout.FindNeighbor(center, Edge.Right, 450, displays, 23) is null, "No crossing beyond maximum gap.");
        Require(ScreenLayout.FindNeighbor(center, Edge.Left, 250, displays) is { ScreenId: "left", X: < 0, Y: 250 },
            "Left edge must land inside the negative-coordinate screen.");
        Console.WriteLine("PASS: three-screen topology, negative origin, overlap, and maximum gap.");
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
