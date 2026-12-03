using System.Text.Json;
using Baxy.Providers.Windows.Infrastructure;

namespace Baxy.Core.Operations;

/// <summary>
/// What BAXY knows of itself (uso real 2026-12-01: asked about its own repository, the model read memory_recall, as its
/// prompt says about itself, found nothing and searched the web, where other projects came up). Every memory.recall
/// carries it beside the person's records, never as one of them: the version installed (the one the updater compares,
/// <see cref="BaxyUpdateHandler.OwnVersion"/>), the repository only when distribution.json names one
/// (<see cref="BaxyDistribution"/>), the site, and a short manual in the model's language (Assets\baxy-about.v1.json).
/// </summary>
internal sealed record BaxyOwnFacts(BaxyDistribution Distribution, Version Installed)
{
    internal const string Website = "https://baxy.app";
    private const string AboutResource = "Baxy.About.v1.json";
    private static readonly Lazy<(string Spanish, string English)> About = new(ReadAbout);

    /// <summary>The facts of the BAXY this core belongs to.</summary>
    internal static BaxyOwnFacts OfThisCore() =>
        new(BaxyDistribution.OfCore(AppContext.BaseDirectory), BaxyUpdateHandler.OwnVersion());

    internal BaxyFactsWireResult ForModel() => new(
        Installed.ToString(3),
        Distribution.Repository is { } repository ? "https://github.com/" + repository : null,
        Website,
        ModelLanguage.Say(About.Value.Spanish, About.Value.English));

    private static (string Spanish, string English) ReadAbout()
    {
        using Stream resource = typeof(BaxyOwnFacts).Assembly.GetManifestResourceStream(AboutResource)
            ?? throw new InvalidOperationException("BAXY's manual is not embedded in the core.");
        using JsonDocument document = JsonDocument.Parse(resource);
        JsonElement root = document.RootElement;
        return (root.GetProperty("es").GetString()!, root.GetProperty("en").GetString()!);
    }
}
