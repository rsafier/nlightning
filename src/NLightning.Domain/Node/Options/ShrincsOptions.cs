namespace NLightning.Domain.Node.Options;

/// <summary>Where the node keeps the one-time counters of SHRINCS keys.</summary>
public enum ShrincsCounterStoreKind
{
    /// <summary>Nowhere: every stateful SHRINCS signature is refused (the default).</summary>
    None = 0,

    /// <summary>The node's database, under the node write fence (NL-1438).</summary>
    Database = 1
}

/// <summary>
/// The experimental SHRINCS signer of the node (section <c>Shrincs</c>; NL-1430, plan
/// <c>docs/agents/P2MR_PQC_PLAN.md</c>). Nothing in the node signs with SHRINCS by default.
/// </summary>
public sealed class ShrincsOptions
{
    public const string SectionName = "Shrincs";

    /// <summary>
    /// <see cref="ShrincsCounterStoreKind.Database"/> lets the node's SHRINCS service sign statefully through the
    /// database counter store. Honoured only with <c>Features:AllowExperimentalFeatures=true</c>; otherwise, and by
    /// default, every stateful signature is refused.
    /// </summary>
    public ShrincsCounterStoreKind CounterStore { get; set; } = ShrincsCounterStoreKind.None;

    /// <summary>Whether the database store may hand out counters under these options.</summary>
    public bool IsDatabaseStoreEnabled(FeatureOptions features) =>
        CounterStore == ShrincsCounterStoreKind.Database && features.AllowExperimentalFeatures;
}