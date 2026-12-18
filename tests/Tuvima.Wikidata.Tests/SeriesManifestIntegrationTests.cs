namespace Tuvima.Wikidata.Tests;

/// <summary>
/// Integration tests for the generic series manifest service against the live Wikidata API.
/// </summary>
[Trait("Category", "Integration")]
public class SeriesManifestIntegrationTests : IDisposable
{
    private readonly WikidataReconciler _reconciler;

    public SeriesManifestIntegrationTests()
    {
        _reconciler = new WikidataReconciler(new WikidataReconcilerOptions
        {
            UserAgent = "Tuvima.Wikidata.Tests/3.5.0 (https://github.com/Tuvima/wikidata)"
        });
    }

    [Fact]
    public async Task GetManifestAsync_TheExpanse_ReturnsShapeAndProvenance()
    {
        var manifest = await _reconciler.Series.GetManifestAsync(new SeriesManifestRequest
        {
            SeriesQid = "Q19610143",
            MaxItems = 100
        });

        Assert.Equal("Q19610143", manifest.SeriesQid);
        Assert.NotEmpty(manifest.Items);
        Assert.Contains(manifest.Items, item => item.Label?.Contains("Leviathan Wakes", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Contains(manifest.Items, item => item.Label?.Contains("Caliban", StringComparison.OrdinalIgnoreCase) == true);
        var evidence = string.Join(Environment.NewLine, manifest.Items.Select(item =>
            $"{item.Qid} {item.Label}: {item.MembershipScope}, expanded={item.IsExpandedFromCollection}, " +
            $"parent={item.ParentCollectionQid} {item.ParentCollectionLabel}, " +
            $"ordinal={item.RawSeriesOrdinal}@{item.OrdinalScopeQid}, sources={string.Join(',', item.SourceProperties)}"));
        var churn = manifest.Items.Where(item =>
            item.Label?.Contains("The Churn", StringComparison.OrdinalIgnoreCase) == true).ToList();
        Assert.True(churn.Count == 1, $"Expected one row for The Churn.\n{evidence}");
        var story = churn[0];
        if (story.IsExpandedFromCollection)
        {
            // Collection expansion takes precedence over an unnumbered part-of link.
            Assert.True(
                story.MembershipScope == SeriesManifestItemScope.CollectedContent
                && !string.IsNullOrWhiteSpace(story.ParentCollectionQid)
                && story.ParentCollectionLabel?.Replace('’', '\'').Contains("Memory's Legion", StringComparison.OrdinalIgnoreCase) == true
                && story.SourceProperties.Contains("P527")
                && story.Relationships.Any(r => r.PropertyId == "P527" && r.Direction == "Incoming"
                    && r.TargetQid == story.ParentCollectionQid),
                $"Expected The Churn as collected content of Memory's Legion.\n{evidence}");
        }
        else
        {
            Assert.True(
                story.MembershipScope == SeriesManifestItemScope.Supplementary
                && story.SourceProperties.Contains("P361")
                && story.Relationships.Any(r => r.PropertyId == "P361" && r.Direction == "Outgoing"
                    && r.TargetQid == manifest.SeriesQid),
                $"Expected a direct supplementary link from The Churn to The Expanse.\n{evidence}");
        }
        Assert.True(
            manifest.ExpectedCounts.Any(fact =>
                fact.Scope == SeriesManifestItemScope.MainSequence
                && fact.Count == 9),
            evidence);
        Assert.All(manifest.Items, item => Assert.NotEmpty(item.SourceProperties));
        Assert.True(
            manifest.Items.Any(item => item.IsExpandedFromCollection || item.IsCollection || item.Relationships.Count > 0) ||
            manifest.Warnings.Count > 0,
            "Expected relationship provenance or warnings to make partial Wikidata coverage visible.");
    }

    public void Dispose() => _reconciler.Dispose();
}
