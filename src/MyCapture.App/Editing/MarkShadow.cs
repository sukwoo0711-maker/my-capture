namespace MyCapture.App.Editing;

/// <summary>
/// The soft shadow under a mark of the current look: how dark it is at a distance from the mark's edge,
/// and the shapes that give that when laid over one another. Distances are in the mark's own unit.
/// </summary>
internal static class MarkShadow
{
    /// <summary>One shape of a shadow: how far it reaches past the mark's edge, and its opacity.</summary>
    internal readonly record struct Step(double Reach, double Opacity);

    /// <summary>How far a shadow lies below its mark.</summary>
    internal const double Drop = 0.8;

    /// <summary>How far a shadow reaches from the edge.</summary>
    internal const double Reach = 2.8;

    /// <summary>The largest unit, in pixels, whose shadow needs no more than the few steps below.</summary>
    private const double SmallUnit = 1.6;

    /// <summary>The widest band of one darkness, in pixels, that does not show as a contour.</summary>
    private const double WidestBand = 1.3;

    private static readonly Step[] FewSteps = [new(2.3, 0.05), new(1.4, 0.07), new(0.7, 0.10)];
    private static readonly Step[][] ManySteps = [.. Enumerable.Range(4, 9).Select(Smooth)];

    /// <summary>The shapes for a mark whose unit is <paramref name="unit"/> pixels, from the outside in.</summary>
    internal static ReadOnlySpan<Step> StepsFor(double unit) => unit <= SmallUnit ? FewSteps
        : ManySteps[Math.Clamp((int)Math.Ceiling(Reach * unit / WidestBand) - 4, 0, ManySteps.Length - 1)];

    /// <summary>The shadow's opacity <paramref name="away"/> from the edge: the curve <see cref="FewSteps"/> follow.</summary>
    internal static double OpacityAt(double away) => 0.25 * Math.Pow(Math.Clamp(1 - (away / Reach), 0, 1), 1.7);

    /// <summary><paramref name="count"/> bands of even width, each as dark as the curve is in its middle.</summary>
    private static Step[] Smooth(int count)
    {
        double band = Reach / (count + 0.5), outside = 0;
        var steps = new Step[count];
        for (int i = 0; i < count; i++)
        {
            double inner = count - 1 - i, dark = OpacityAt((inner + 0.5) * band);
            // Lies over every step outside it, so it adds only what they lack.
            steps[i] = new Step((inner + 1) * band, 1 - ((1 - dark) / (1 - outside)));
            outside = dark;
        }

        return steps;
    }
}
