namespace KeyLink.Desktop.Platform.Input;

internal static class HidKeys
{
    // USB keyboard page 07 indexed by HID usage. Extended Windows scan
    // codes carry E0 in their high byte. -1 denotes no macOS equivalent.
    private static readonly (int Hid, int Windows, int Mac)[] Keys =
    [
        (4,0x1e,0),(5,0x30,11),(6,0x2e,8),(7,0x20,2),(8,0x12,14),(9,0x21,3),
        (10,0x22,5),(11,0x23,4),(12,0x17,34),(13,0x24,38),(14,0x25,40),(15,0x26,37),
        (16,0x32,46),(17,0x31,45),(18,0x18,31),(19,0x19,35),(20,0x10,12),(21,0x13,15),
        (22,0x1f,1),(23,0x14,17),(24,0x16,32),(25,0x2f,9),(26,0x11,13),(27,0x2d,7),
        (28,0x15,16),(29,0x2c,6),
        (30,0x02,18),(31,0x03,19),(32,0x04,20),(33,0x05,21),(34,0x06,23),
        (35,0x07,22),(36,0x08,26),(37,0x09,28),(38,0x0a,25),(39,0x0b,29),
        (40,0x1c,36),(41,0x01,53),(42,0x0e,51),(43,0x0f,48),(44,0x39,49),
        (45,0x0c,27),(46,0x0d,24),(47,0x1a,33),(48,0x1b,30),(49,0x2b,42),
        (51,0x27,41),(52,0x28,39),(53,0x29,50),(54,0x33,43),(55,0x34,47),(56,0x35,44),
        (57,0x3a,57),(58,0x3b,122),(59,0x3c,120),(60,0x3d,99),(61,0x3e,118),
        (62,0x3f,96),(63,0x40,97),(64,0x41,98),(65,0x42,100),(66,0x43,101),
        (67,0x44,109),(68,0x57,103),(69,0x58,111),
        (73,0xe052,114),(74,0xe047,115),(75,0xe049,116),(76,0xe053,117),(77,0xe04f,119),
        (78,0xe051,121),(79,0xe04d,124),(80,0xe04b,123),(81,0xe050,125),(82,0xe048,126),
        (83,0x45,71),(84,0xe035,75),(85,0x37,67),(86,0x4a,78),(87,0x4e,69),(88,0xe01c,76),
        (89,0x4f,83),(90,0x50,84),(91,0x51,85),(92,0x4b,86),(93,0x4c,87),(94,0x4d,88),
        (95,0x47,89),(96,0x48,91),(97,0x49,92),(98,0x52,82),(99,0x53,65),(100,0x56,10),
        (101,0xe05d,-1),
        (224,0x1d,59),(225,0x2a,56),(226,0x38,58),(227,0xe05b,55),
        (228,0xe01d,62),(229,0x36,60),(230,0xe038,61),(231,0xe05c,54)
    ];

    internal static readonly Dictionary<int, int> FromWindows = Keys.ToDictionary(key => key.Windows, key => key.Hid);
    internal static readonly Dictionary<int, int> ToWindows = Keys.ToDictionary(key => key.Hid, key => key.Windows);
    internal static readonly Dictionary<int, int> FromMac = Keys.Where(key => key.Mac >= 0).ToDictionary(key => key.Mac, key => key.Hid);
    internal static readonly Dictionary<int, int> ToMac = Keys.Where(key => key.Mac >= 0).ToDictionary(key => key.Hid, key => key.Mac);
}
