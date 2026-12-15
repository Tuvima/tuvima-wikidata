using Tuvima.Wikidata.Internal;
using Tuvima.Wikidata.Internal.Json;

namespace Tuvima.Wikidata.Services;

/// <summary>
/// Wikipedia article URL resolution, summaries, and section content extraction.
/// Obtained via <see cref="WikidataReconciler.Wikipedia"/>.
/// </summary>
public sealed class WikipediaService
{
    private readonly ReconcilerContext _ctx;

    internal WikipediaService(ReconcilerContext ctx) => _ctx = ctx;

    /// <summary>
    /// Resolves Wikipedia article URLs for the given QIDs.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetWikipediaUrlsAsync(
        IReadOnlyList<string> qids, string language = "en", CancellationToken cancellationToken = default)
    {
        var entities = await _ctx.EntityFetcher.FetchEntitiesWithSitelinksAsync(qids, language, cancellationToken)
            .ConfigureAwait(false);

        var siteKey = $"{language}wiki";
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (id, entity) in entities)
        {
            if (entity.Sitelinks?.TryGetValue(siteKey, out var sitelink) == true &&
                !string.IsNullOrEmpty(sitelink.Title))
            {
                result[id] = $"https://{language}.wikipedia.org/wiki/{Uri.EscapeDataString(sitelink.Title)}";
            }
            else
            {
                _ctx.Diagnostics.RecordFailure(
                    WikidataFailureKind.NoSitelink,
                    "wikipedia.sitelink",
                    $"No {language} Wikipedia sitelink exists for {id}.",
                    id);
            }
        }

        return result;
    }

    /// <summary>
    /// Fetches Wikipedia article summaries for the given QIDs.
    /// </summary>
    public async Task<IReadOnlyList<WikipediaSummary>> GetWikipediaSummariesAsync(
        IReadOnlyList<string> qids, string language = "en", CancellationToken cancellationToken = default)
    {
        return await FetchSummariesAsync(qids, language, [language], false, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches Wikipedia summaries with language fallback.
    /// </summary>
    public async Task<IReadOnlyList<WikipediaSummary>> GetWikipediaSummariesAsync(
        IReadOnlyList<string> qids, string language,
        IReadOnlyList<string>? fallbackLanguages, CancellationToken cancellationToken = default)
    {
        var langChain = fallbackLanguages is { Count: > 0 }
            ? new List<string> { language }.Concat(fallbackLanguages.Where(l => !string.Equals(l, language, StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : LanguageFallback.GetFallbackChain(language);

        return await FetchSummariesAsync(qids, language, langChain, true, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<WikipediaSummary>> FetchSummariesAsync(
        IReadOnlyList<string> qids, string language, IEnumerable<string> languages,
        bool includeLanguage, CancellationToken cancellationToken, ISet<string>? linked = null)
    {
        var entities = await _ctx.EntityFetcher.FetchEntitiesWithSitelinksAsync(qids, language, cancellationToken)
            .ConfigureAwait(false);
        var results = new Dictionary<string, WikipediaSummary>(StringComparer.OrdinalIgnoreCase);
        linked ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new HashSet<string>(entities.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var lang in languages)
        {
            var requests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in pending)
            {
                if (entities[id].Sitelinks?.TryGetValue($"{lang}wiki", out var link) == true &&
                    !string.IsNullOrWhiteSpace(link.Title))
                {
                    requests[id] = ArticleTitle(link.Title);
                    linked.Add(id);
                }
            }

            foreach (var summary in await FetchSummaryBatchesAsync(requests, lang, includeLanguage, cancellationToken)
                .ConfigureAwait(false))
            {
                results[summary.EntityId] = summary;
                pending.Remove(summary.EntityId);
            }
            if (pending.Count == 0)
                break;
        }
        foreach (var id in pending)
        {
            var hasLink = linked.Contains(id);
            _ctx.Diagnostics.RecordFailure(hasLink ? WikidataFailureKind.NotFound : WikidataFailureKind.NoSitelink,
                "wikipedia.summary", hasLink ? "No verified article extract." : "No sitelink in the requested languages.", id);
        }
        return results.Values.ToList();
    }

    /// <summary>
    /// Fetches one QID-based Wikipedia summary with language fallback and a typed not-found result.
    /// </summary>
    public async Task<WikipediaSummaryResult> GetWikipediaSummaryAsync(
        string qid,
        string language = "en",
        IReadOnlyList<string>? fallbackLanguages = null,
        CancellationToken cancellationToken = default)
    {
        var batch = await GetWikipediaSummaryResultsAsync([qid], language, fallbackLanguages, cancellationToken)
            .ConfigureAwait(false);
        return batch.TryGetValue(qid, out var result)
            ? result
            : new WikipediaSummaryResult
            {
                EntityId = qid,
                Found = false,
                Language = language,
                FailureKind = WikidataFailureKind.NotFound,
                FailureMessage = "No Wikipedia summary result was produced."
            };
    }

    /// <summary>
    /// Fetches QID-based Wikipedia summaries with preferred language fallback and one result per input QID.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, WikipediaSummaryResult>> GetWikipediaSummaryResultsAsync(
        IReadOnlyList<string> qids,
        string language = "en",
        IReadOnlyList<string>? fallbackLanguages = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(qids);
        var distinct = qids
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var linked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> languages = fallbackLanguages switch
        {
            null => [language],
            { Count: 0 } => LanguageFallback.GetFallbackChain(language),
            _ => fallbackLanguages.Prepend(language).Distinct(StringComparer.OrdinalIgnoreCase)
        };
        var summaries = await FetchSummariesAsync(distinct, language, languages, true, cancellationToken, linked)
            .ConfigureAwait(false);

        var byQid = summaries.ToDictionary(s => s.EntityId, StringComparer.OrdinalIgnoreCase);
        var results = new Dictionary<string, WikipediaSummaryResult>(StringComparer.OrdinalIgnoreCase);

        foreach (var qid in distinct)
        {
            if (byQid.TryGetValue(qid, out var summary))
            {
                results[qid] = new WikipediaSummaryResult
                {
                    EntityId = qid,
                    Found = true,
                    Summary = summary.Extract,
                    PageTitle = summary.Title,
                    PageUrl = summary.ArticleUrl,
                    Language = summary.Language ?? language,
                    SourceProvider = "wikipedia"
                };
            }
            else
            {
                results[qid] = new WikipediaSummaryResult
                {
                    EntityId = qid,
                    Found = false,
                    Language = language,
                    FailureKind = linked.Contains(qid) ? WikidataFailureKind.NotFound : WikidataFailureKind.NoSitelink,
                    FailureMessage = "No verified Wikipedia summary was available for the requested QID in the configured language fallback chain."
                };
            }
        }

        return results;
    }

    /// <summary>
    /// Fetches structured Wikidata/Wikipedia descriptions without blending them with app-side retail data.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, WikidataDescriptionResult>> GetDescriptionsAsync(
        IReadOnlyList<string> qids,
        string language = "en",
        IReadOnlyList<string>? fallbackLanguages = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(qids);
        var distinct = qids
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var entitiesTask = _ctx.EntityFetcher.FetchEntitiesAsync(distinct, language, cancellationToken);
        var summariesTask = GetWikipediaSummaryResultsAsync(distinct, language, fallbackLanguages, cancellationToken);

        await Task.WhenAll(entitiesTask, summariesTask).ConfigureAwait(false);

        var entities = await entitiesTask.ConfigureAwait(false);
        var summaries = await summariesTask.ConfigureAwait(false);
        var results = new Dictionary<string, WikidataDescriptionResult>(StringComparer.OrdinalIgnoreCase);

        foreach (var qid in distinct)
        {
            entities.TryGetValue(qid, out var entity);
            summaries.TryGetValue(qid, out var summary);

            WikidataEntityInfo? mapped = entity is null ? null : EntityMapper.MapEntity(entity, language);
            results[qid] = new WikidataDescriptionResult
            {
                EntityId = qid,
                Found = mapped is not null || summary?.Found == true,
                WikipediaDescription = summary?.Summary,
                WikidataDescription = mapped?.Description,
                ShortDescription = summary?.Found == true ? summary.PageTitle : null,
                Aliases = mapped?.Aliases ?? [],
                Language = summary?.Language ?? language,
                FailureKind = mapped is null && summary?.Found != true ? WikidataFailureKind.NotFound : null,
                FailureMessage = mapped is null && summary?.Found != true
                    ? "No Wikidata entity or Wikipedia description was found for the requested QID."
                    : null
            };
        }

        return results;
    }

    private async Task<IReadOnlyList<WikipediaSummary>> FetchSummaryBatchesAsync(
        IReadOnlyDictionary<string, string> requestedTitles,
        string language,
        bool includeLanguage,
        CancellationToken cancellationToken)
    {
        var results = new List<WikipediaSummary>();
        var batchSize = Math.Clamp(_ctx.Options.WikipediaRateLimit.MaxBatchSize, 1, 50);
        var titles = requestedTitles.Values.Distinct(StringComparer.Ordinal)
            .OrderBy(title => title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < titles.Count; i += batchSize)
        {
            var batch = titles.Skip(i).Take(batchSize).ToList();
            _ctx.Diagnostics.RecordBatch("wikipedia.summary", batch.Count);

            var titlesParam = string.Join('|', batch);
            var query = await QueryPagesAsync(language, titlesParam, true, cancellationToken).ConfigureAwait(false);
            if (query?.Pages is null)
                continue;

            foreach (var page in query.Pages)
            {
                // Several sitelinks can redirect to one article. Only its own item may receive the extract.
                var qid = page.VerifiedItem();
                if (qid is null || !requestedTitles.TryGetValue(qid, out var requested) ||
                    !batch.Contains(requested) || !ResolvesTo(query, requested, page.Title) ||
                    string.IsNullOrWhiteSpace(page.Extract))
                    continue;

                results.Add(new WikipediaSummary
                {
                    EntityId = qid,
                    Title = page.Title,
                    Extract = page.Extract,
                    Description = page.Description,
                    ThumbnailUrl = page.Thumbnail?.Source,
                    ArticleUrl = page.FullUrl
                        ?? $"https://{language}.wikipedia.org/wiki/{Uri.EscapeDataString(page.Title)}",
                    Language = includeLanguage ? language : null
                });
            }
        }

        return results;
    }

    // A section anchor has no independent Wikidata identity.
    private static string ArticleTitle(string title) => title.Split('#', 2)[0].Replace('_', ' ');

    private static bool ResolvesTo(WikipediaSummaryBatchQuery query, string requested, string target)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(requested))
        {
            var mapping = query.Normalized?.FirstOrDefault(m => m.From == requested)
                ?? query.Redirects?.FirstOrDefault(m => m.From == requested);
            if (mapping is null)
                return requested == target;
            requested = mapping.To;
        }
        return false;
    }

    private async Task<WikipediaSummaryBatchQuery?> QueryPagesAsync(
        string language, string titles, bool extract, CancellationToken token)
    {
        var props = extract ? "extracts|pageimages|info|description|pageprops" : "info|pageprops";
        var url = $"https://{language}.wikipedia.org/w/api.php?action=query&prop={props}" +
                  "&ppprop=wikibase_item|disambiguation&inprop=url&redirects=1&format=json&formatversion=2" +
                  (extract ? "&exintro=1&explaintext=1&exlimit=max&pithumbsize=320&piprop=thumbnail" : "") +
                  $"&titles={Uri.EscapeDataString(titles)}";
        var json = await _ctx.ResilientClient.GetStringAsync(url, token).ConfigureAwait(false);
        return ProviderJson.Deserialize(json, WikidataJsonContext.Default.WikipediaSummaryBatchResponse,
            "wikipedia.summary")?.Query;
    }

    /// <summary>Resolves one Wikipedia article to its final non-disambiguation Wikidata item.</summary>
    public async Task<string?> ResolveArticleQidAsync(string language, string title, CancellationToken cancellationToken = default)
    {
        var page = await ResolvePageAsync(language, title, cancellationToken).ConfigureAwait(false);
        return page?.VerifiedItem();
    }

    private async Task<WikipediaSummaryBatchPage?> ResolvePageAsync(string language, string title, CancellationToken token)
    {
        var requested = ArticleTitle(title);
        if (string.IsNullOrWhiteSpace(requested) || requested.Contains('|') ||
            !System.Text.RegularExpressions.Regex.IsMatch(language, @"\A[a-z][a-z0-9-]{0,30}\z"))
            return null;
        var query = await QueryPagesAsync(language, requested, false, token).ConfigureAwait(false);
        if (query?.Pages is not [var page] || !ResolvesTo(query, requested, page.Title))
            return null;
        return page;
    }

    private async Task<long?> VerifiedPageIdAsync(string qid, string language, string title, CancellationToken token)
    {
        var page = await ResolvePageAsync(language, title, token).ConfigureAwait(false);
        return page is { PageId: > 0 } && string.Equals(page.VerifiedItem(), qid, StringComparison.OrdinalIgnoreCase)
            ? page.PageId : null;
    }

    /// <summary>
    /// Gets the table of contents for Wikipedia articles of the specified entities.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<WikipediaSection>>> GetWikipediaSectionsAsync(
        IReadOnlyList<string> qids, string language = "en",
        CancellationToken cancellationToken = default)
    {
        var entities = await _ctx.EntityFetcher.FetchEntitiesWithSitelinksAsync(qids, language, cancellationToken)
            .ConfigureAwait(false);

        var siteKey = $"{language}wiki";
        var qidToTitle = new Dictionary<string, string>();

        foreach (var (id, entity) in entities)
        {
            if (entity.Sitelinks?.TryGetValue(siteKey, out var sitelink) == true &&
                !string.IsNullOrEmpty(sitelink.Title))
            {
                qidToTitle[id] = sitelink.Title;
            }
            else
            {
                _ctx.Diagnostics.RecordFailure(
                    WikidataFailureKind.NoSitelink,
                    "wikipedia.sections",
                    $"No {language} Wikipedia sitelink exists for {id}.",
                    id);
            }
        }

        if (qidToTitle.Count == 0)
            return new Dictionary<string, IReadOnlyList<WikipediaSection>>();

        var result = new Dictionary<string, IReadOnlyList<WikipediaSection>>(StringComparer.OrdinalIgnoreCase);

        var fetched = await BoundedAsync.SelectAsync(qidToTitle.ToArray(), _ctx.Options.MaxConcurrency, async (kvp, token) =>
        {
            try
            {
                var pageId = await VerifiedPageIdAsync(kvp.Key, language, kvp.Value, token).ConfigureAwait(false);
                if (pageId is null)
                    return (Qid: kvp.Key, Sections: (IReadOnlyList<WikipediaSection>?)null);
                var url = $"https://{language}.wikipedia.org/w/api.php?action=parse" +
                          $"&pageid={pageId}&prop=tocdata&format=json";
                var json = await _ctx.ResilientClient.GetStringAsync(url, token)
                    .ConfigureAwait(false);
                var response = ProviderJson.Deserialize(
                    json,
                    WikidataJsonContext.Default.ParseResponse,
                    "parse.toc");

                if (response?.Parse?.TocData?.Sections is { Count: > 0 } sections)
                {
                    return (Qid: kvp.Key, Sections: (IReadOnlyList<WikipediaSection>)sections
                        .Select(s => new WikipediaSection
                        {
                            Title = HtmlTextExtractor.StripInlineHtml(s.Line),
                            Index = int.TryParse(s.Index, out var idx) ? idx : 0,
                            Level = s.HLevel,
                            Number = s.Number,
                            Anchor = s.Anchor
                        })
                        .ToList());
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (WikidataProviderException)
            {
                throw;
            }
            catch
            {
                // Skip on failure
            }
            return (Qid: kvp.Key, Sections: (IReadOnlyList<WikipediaSection>?)null);
        }, cancellationToken).ConfigureAwait(false);
        foreach (var item in fetched)
        {
            if (item.Sections is not null)
                result[item.Qid] = item.Sections;
        }

        return result;
    }

    /// <summary>
    /// Fetches the content of a specific Wikipedia article section as plain text.
    /// </summary>
    public async Task<string?> GetWikipediaSectionContentAsync(
        string qid, int sectionIndex, string language = "en",
        CancellationToken cancellationToken = default)
    {
        var pageId = await ResolveWikipediaPageIdAsync(qid, language, cancellationToken).ConfigureAwait(false);
        if (pageId is null)
            return null;

        var text = await FetchSectionText(pageId.Value, sectionIndex, language, cancellationToken)
            .ConfigureAwait(false);
        if (text is null)
            return null;

        text = HtmlTextExtractor.StripLeadingHeading(text);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>
    /// Fetches a Wikipedia section and all its subsections as a structured list.
    /// </summary>
    public async Task<IReadOnlyList<SectionContent>?> GetWikipediaSectionWithSubsectionsAsync(
        string qid, int sectionIndex, string language = "en",
        CancellationToken cancellationToken = default)
    {
        var toc = await GetWikipediaSectionsAsync([qid], language, cancellationToken).ConfigureAwait(false);
        if (!toc.TryGetValue(qid, out var sections))
            return null;

        var targetSection = sections.FirstOrDefault(s => s.Index == sectionIndex);
        if (targetSection is null)
            return null;

        var sectionIndices = new List<(int Index, string Title)> { (targetSection.Index, targetSection.Title) };

        var foundTarget = false;
        foreach (var s in sections)
        {
            if (s.Index == sectionIndex)
            {
                foundTarget = true;
                continue;
            }
            if (!foundTarget)
                continue;
            if (s.Level <= targetSection.Level)
                break;
            sectionIndices.Add((s.Index, s.Title));
        }

        var pageId = await ResolveWikipediaPageIdAsync(qid, language, cancellationToken).ConfigureAwait(false);
        if (pageId is null)
            return null;

        var results = await BoundedAsync.SelectAsync(sectionIndices, _ctx.Options.MaxConcurrency, async (si, token) =>
        {
            var text = await FetchSectionText(pageId.Value, si.Index, language, token)
                .ConfigureAwait(false);
            if (text is not null)
                text = HtmlTextExtractor.StripLeadingHeading(text);
            return (si.Title, Content: string.IsNullOrWhiteSpace(text) ? null : text!.Trim());
        }, cancellationToken).ConfigureAwait(false);

        var content = results
            .Where(r => r.Content is not null)
            .Select(r => new SectionContent { Title = r.Title, Content = r.Content! })
            .ToList();

        return content.Count > 0 ? content : null;
    }

    private async Task<long?> ResolveWikipediaPageIdAsync(string qid, string language, CancellationToken cancellationToken)
    {
        var entities = await _ctx.EntityFetcher.FetchEntitiesWithSitelinksAsync([qid], language, cancellationToken)
            .ConfigureAwait(false);

        var siteKey = $"{language}wiki";
        if (!entities.TryGetValue(qid, out var entity) ||
            entity.Sitelinks?.TryGetValue(siteKey, out var sitelink) != true ||
            string.IsNullOrEmpty(sitelink!.Title))
        {
            _ctx.Diagnostics.RecordFailure(
                WikidataFailureKind.NoSitelink,
                "wikipedia.sitelink",
                $"No {language} Wikipedia sitelink exists for {qid}.",
                qid);
            return null;
        }

        return await VerifiedPageIdAsync(qid, language, sitelink.Title, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> FetchSectionText(long pageId, int sectionIndex, string language, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"https://{language}.wikipedia.org/w/api.php?action=parse" +
                      $"&pageid={pageId}&section={sectionIndex}" +
                      "&prop=text&format=json";
            var json = await _ctx.ResilientClient.GetStringAsync(url, cancellationToken)
                .ConfigureAwait(false);
            var response = ProviderJson.Deserialize(
                json,
                WikidataJsonContext.Default.ParseResponse,
                "parse.section");

            if (response?.Error is not null || response?.Parse?.Text?.Html is null)
                return null;

            var text = HtmlTextExtractor.ExtractText(response.Parse.Text.Html);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WikidataProviderException ex) when (ex.Kind == WikidataFailureKind.NotFound)
        {
            // "nosuchsection" / "missingtitle": the documented contract is a null result.
            return null;
        }
        catch (WikidataProviderException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
