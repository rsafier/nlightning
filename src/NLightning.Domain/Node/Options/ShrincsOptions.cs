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

    /// <summary>
    /// What is wrong with the section: an unknown store, or the database store without the experimental feature
    /// gate (it would silently refuse every signature).
    /// </summary>
    public IReadOnlyList<string> GetValidationErrors(FeatureOptions features)
    {
        var errors = new List<string>();
        if (CounterStore is not (ShrincsCounterStoreKind.None or ShrincsCounterStoreKind.Database))
            errors.Add($"{SectionName}:{nameof(CounterStore)} must be None or Database");
        else if (CounterStore == ShrincsCounterStoreKind.Database && !features.AllowExperimentalFeatures)
            errors.Add($"{SectionName}:{nameof(CounterStore)}=Database is experimental: set "
                     + $"Features:{nameof(FeatureOptions.AllowExperimentalFeatures)}=true as well, or remove it");

        return errors;
    }

    /// <summary>Whether the database store may hand out counters under these options.</summary>
    public bool IsDatabaseStoreEnabled(FeatureOptions features) =>
        CounterStore == ShrincsCounterStoreKind.Database && features.AllowExperimentalFeatures;
}