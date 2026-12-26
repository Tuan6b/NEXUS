using Avalonia.Animation.Easings;

namespace Nexus.App.Controls;

public static class Motion
{
    public static bool Reduced { get; set; } // Settings, Appearance

    // Damped spring from 0 to 1 over t = 0..1. zeta .62 overshoots a little, .85 barely.
    public static double Spring(double t, double zeta = .62)
    {
        if (t >= 1 || Reduced) return 1;
        var w = Math.Sqrt(1 - zeta * zeta);
        var x = t * 5.2 / zeta;
        return 1 - Math.Exp(-zeta * x) * (Math.Cos(w * x) + zeta / w * Math.Sin(w * x));
    }
}

public sealed class NexusSpring : Easing
{
    public override double Ease(double progress) => Motion.Spring(progress);
}
