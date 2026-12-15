using System.Net;
using System.Text.Json;

namespace Tuvima.Wikidata.Tests;

public class WikipediaIdentityTests
{
    [Theory]
    [InlineData("Q1", false, true)]
    [InlineData("Q2", false, false)]
    [InlineData(null, false, false)]
    [InlineData("Q1", true, false)]
    public async Task FinalArticleOwnsSummaryAndSections(string? target, bool ambiguous, bool accepted)
    {
        var properties = new Dictionary<string, string>();
        if (target != null)
            properties["wikibase_item"] = target;
        if (ambiguous)
            properties["disambiguation"] = "";

        var handler = new TestHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!;
            if (url.Query.Contains("wbgetentities"))
                return Task.FromResult(TestHttpMessageHandler.Json(TestPayloads.EntityResponse(
                    TestPayloads.Entity("Q1", "Person", sitelinks: TestPayloads.Sitelinks(("enwiki", "Alias#Member"))))));
            if (url.Query.Contains("action=parse"))
            {
                Assert.True(accepted);
                Assert.Contains("pageid=17", url.Query);
                return Task.FromResult(TestHttpMessageHandler.Json("""{"parse":{"text":{"*":"<p>Section</p>"}}}"""));
            }

            Assert.Contains("pageprops", url.Query);
            Assert.Contains("titles=Alias", url.Query);
            Assert.DoesNotContain("Member", url.Query);
            return Task.FromResult(TestHttpMessageHandler.Json(JsonSerializer.Serialize(new
            {
                query = new
                {
                    redirects = new[] { new { from = "Alias", to = "Target", tofragment = "Member" } },
                    pages = new[] { new { title = "Target", pageid = 17, pageprops = properties, extract = "Lead" } }
                }
            })));
        });
        using var reconciler = TestPayloads.CreateReconciler(handler);
        var summary = await reconciler.Wikipedia.GetWikipediaSummaryAsync("Q1");
        Assert.Equal(accepted, summary.Found);
        Assert.Equal(accepted ? "Lead" : null, summary.Summary);
        Assert.Equal(accepted ? "Section" : null, await reconciler.Wikipedia.GetWikipediaSectionContentAsync("Q1", 1));
        Assert.Equal(ambiguous ? null : target, await reconciler.Wikipedia.ResolveArticleQidAsync("en", "Alias#Member"));
    }

    [Fact]
    public async Task WrongLanguageTargetFallsThroughToVerifiedRedirectChain()
    {
        var handler = new TestHttpMessageHandler((request, _) =>
        {
            var payload = request.RequestUri!.Host switch
            {
                "de.wikipedia.org" => """{"query":{"pages":[{"title":"Name","pageprops":{"wikibase_item":"Q2"},"extract":"Wrong"}]}}""",
                "en.wikipedia.org" => """
                    {"query":{"normalized":[{"from":"alias","to":"Alias"}],
                    "redirects":[{"from":"Second","to":"Final"},{"from":"Alias","to":"Second"}],
                    "pages":[{"title":"Final","pageprops":{"wikibase_item":"Q1"},"extract":"Correct"}]}}
                    """,
                _ => TestPayloads.EntityResponse(TestPayloads.Entity("Q1", "Name",
                    sitelinks: TestPayloads.Sitelinks(("dewiki", "Name"), ("enwiki", "alias"))))
            };
            return Task.FromResult(TestHttpMessageHandler.Json(payload));
        });
        using var reconciler = TestPayloads.CreateReconciler(handler);
        var summary = Assert.Single(await reconciler.GetWikipediaSummariesAsync(["Q1"], "de", ["en"]));
        Assert.Equal("Correct", summary.Extract);
        Assert.Equal("en", summary.Language);
    }

    [Fact]
    public async Task ConvergingRedirectsOnlyReturnTheOwner()
    {
        var handler = new TestHttpMessageHandler((request, _) => Task.FromResult(TestHttpMessageHandler.Json(
            request.RequestUri!.Query.Contains("wbgetentities")
                ? TestPayloads.EntityResponse(
                    TestPayloads.Entity("Q1", "Member", sitelinks: TestPayloads.Sitelinks(("enwiki", "Member"))),
                    TestPayloads.Entity("Q2", "Band", sitelinks: TestPayloads.Sitelinks(("enwiki", "Band"))))
                : """{"query":{"redirects":[{"from":"Member","to":"Band"}],"pages":[{"title":"Band","pageprops":{"wikibase_item":"Q2"},"extract":"Group"}]}}""")));
        using var reconciler = TestPayloads.CreateReconciler(handler);
        var descriptions = await reconciler.Wikipedia.GetDescriptionsAsync(["Q2", "Q1"]);
        Assert.Null(descriptions["Q1"].WikipediaDescription);
        Assert.Equal("Group", descriptions["Q2"].WikipediaDescription);
    }

    [Fact]
    public async Task InaccessibleArticleCannotResolveAnIdentity()
    {
        var handler = new TestHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        using var reconciler = TestPayloads.CreateReconciler(handler);
        await Assert.ThrowsAsync<WikidataProviderException>(() =>
            reconciler.Wikipedia.ResolveArticleQidAsync("en", "Blocked"));
    }
}
