namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>The description on every firewall policy Fix it for me creates, shown in UniFi Network.</summary>
internal static class FixPolicyDescription
{
    public const string Text = "Created by Network Optimizer's Fix it for me feature";

    // Never drop it: policies carrying it are on consoles, and a later fix has to recognize them as its own.
    private const string Earlier = "Fix it for me";

    /// <summary>True for a policy Fix it for me created, whichever description it was given.</summary>
    public static bool IsOwn(string? description) => description is Text or Earlier;
}
