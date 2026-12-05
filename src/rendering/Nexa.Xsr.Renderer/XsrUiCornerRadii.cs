namespace Nexa.Xsr.Renderer;

/// <summary>Shared corner hierarchy for product surfaces.</summary>
public static class XsrUiCornerRadii
{
    public const double Surface = 12;
    public const double Inset = 8;
    public const double Compact = 6;

    public static double Pill(double height) => Math.Max(0, height) / 2;
}
