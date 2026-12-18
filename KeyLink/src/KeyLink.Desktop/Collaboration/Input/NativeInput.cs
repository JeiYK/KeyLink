using KeyLink.Topology;

namespace KeyLink.Desktop.Collaboration.Input;

internal enum InputKind { Move, KeyDown, KeyUp, ButtonDown, ButtonUp, Wheel, HorizontalWheel }

internal readonly record struct PhysicalInput(InputKind Kind, int Code, int X, int Y, int Dx = 0, int Dy = 0);

internal interface INativeInput : IDisposable
{
    bool Available { get; }
    ScreenPoint Cursor { get; }
    bool Move(ScreenPoint point);
    bool SupportsKey(int usage);
    bool Key(int usage, bool down);
    bool Button(int button, bool down);
    bool Wheel(int amount, bool horizontal);
    bool Enable(Func<PhysicalInput, bool> capture);
}
