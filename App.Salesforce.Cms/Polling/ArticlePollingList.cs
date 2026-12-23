using RestSharp;
using Apps.Salesforce.Cms.Api;
using Apps.Salesforce.Cms.Extensions;
using Apps.Salesforce.Cms.Helper;
using Apps.Salesforce.Cms.Models.Dtos;
using Apps.Salesforce.Cms.Models.Requests;
using Apps.Salesforce.Cms.Models.Responses;
using Apps.Salesforce.Cms.Models.Utility.Wrappers;
using Apps.Salesforce.Cms.Polling.Models;
using Blackbird.Applications.SDK.Blueprints;
using Blackbird.Applications.Sdk.Common;
using Blackbird.Applications.Sdk.Common.Polling;
using Blackbird.Applications.Sdk.Common.Invocation;

namespace Apps.Salesforce.Cms.Polling;

[PollingEventList("Articles")]
public class ArticlePollingList(InvocationContext invocationContext) : SalesforceInvocable(invocationContext)
{
    private const int VisibilityBatchSize = 100;

    [MultipleEvents, PollingEvent("On article created or updated", "Triggered when an article is created or updated")]
    public async Task<PollingEventResponse<DateAndProcessedIdsMemory, List<MasterArticleDto>>> OnArticlesUpdated(
        PollingEventRequest<DateAndProcessedIdsMemory> request)
    {
        if (request.Memory is null)
            return new() { FlyBird = false, Memory = new() { LastInteractionDate = DateTime.UtcNow } };

        string query = $"""
                        SELECT 
                            KnowledgeArticleId, LastModifiedDate
                        FROM 
                            Knowledge__kav 
                        WHERE 
                            LastModifiedDate >= {request.Memory.LastInteractionDate.ToSoqlDate()} AND 
                            IsLatestVersion = true
                        ORDER BY LastModifiedDate ASC
                        LIMIT 2000
                        """;
        
        var versions = await Client.ExecuteQuery<ArticleVersionDto>(query);
        
        // An article can have several updated versions (one per lang). Keep only the latest date
        var updatedArticles = versions
            .Where(x => !string.IsNullOrWhiteSpace(x.KnowledgeArticleId))
            .GroupBy(x => x.KnowledgeArticleId)
            .Select(g => (Id: g.Key, LastModifiedDate: g.Max(x => x.LastModifiedDate)));

        var (batch, memory) = updatedArticles.TakeNextBatch(request.Memory, x => x.LastModifiedDate, x => x.Id);
        var articles = await FetchMasterArticles(batch.Select(x => x.Id));
        
        return new()
        {
            FlyBird = articles.Count > 0,
            Result = articles,
            Memory = memory
        };
    }

    [MultipleEvents, PollingEvent("On article created", "Triggered when an article is created")]
    public async Task<PollingEventResponse<DateAndProcessedIdsMemory, List<MasterArticleDto>>> OnArticlesCreated(
        PollingEventRequest<DateAndProcessedIdsMemory> request)
    {
        if (request.Memory is null)
            return new() { FlyBird = false, Memory = new() { LastInteractionDate = DateTime.UtcNow } };
        
        string query = $"""
                        SELECT 
                            Id, CreatedDate
                        FROM 
                            KnowledgeArticle 
                        WHERE 
                            CreatedDate >= {request.Memory.LastInteractionDate.ToSoqlDate()} AND 
                            IsDeleted = false
                        ORDER BY CreatedDate ASC
                        LIMIT 2000
                        """;
        
        var createdArticles = await Client.ExecuteQuery<MasterArticleDto>(query);
        
        var (batch, memory) = createdArticles.TakeNextBatch(request.Memory, x => x.CreatedDate, x => x.ContentId);
        var articles = await FetchMasterArticles(batch.Select(x => x.ContentId));
        
        return new()
        {
            FlyBird = articles.Count > 0,
            Result = articles,
            Memory = memory
        };
    }

    [MultipleEvents, BlueprintEventDefinition(BlueprintEvent.ContentCreatedOrUpdated)]
    [PollingEvent("On article published", "Triggered when an article is published")]
    public async Task<PollingEventResponse<DateAndProcessedIdsMemory, List<ArticleDto>>> OnPublishedArticlesCreated(
        PollingEventRequest<DateAndProcessedIdsMemory> request,
        [PollingEventParameter] CategoryFilterRequest category,
        [PollingEventParameter] VisibilityFilterRequest visibility)
    {
        if (request.Memory is null)
            return new() { FlyBird = false, Memory = new() { LastInteractionDate = DateTime.UtcNow } };

        var langEndpoint = "/services/data/v57.0/knowledgeManagement/settings";
        var langRequest = new SalesforceRequest(langEndpoint, Method.Get, Creds);
        var languageDetails = await Client.ExecuteWithErrorHandling<KnowledgeSettingsDto>(langRequest);
        var locale = languageDetails?.DefaultLanguage ?? "en_US";

        var publishedArticles = await FetchPublishedArticles(locale, request.Memory.LastInteractionDate.ToUniversalTime());
        var recentArticles = publishedArticles.GroupBy(a => a.Id).Select(g => g.OrderByDescending(x => x.LastPublishedDate).First());
        
        var (batch, memory) = recentArticles.TakeNextBatch(request.Memory, x => x.LastPublishedDate, x => x.Id);

        var visMap = await LoadVisibilityByArticleIdAsync(batch.Select(a => a.Id), locale);
        var visibilityFiltered = batch.Select(a =>
        {
            if (visMap.TryGetValue(a.Id, out var v))
            {
                a.IsVisibleInPkb = v.IsVisibleInPkb;
                a.IsVisibleInCsp = v.IsVisibleInCsp;
            }
            return a;
        });

        if (visibility?.IsVisibleInPkb is bool wantPkb)
            visibilityFiltered = visibilityFiltered.Where(a => (a.IsVisibleInPkb ?? false) == wantPkb);

        if (visibility?.IsVisibleInCsp is bool wantCsp)
            visibilityFiltered = visibilityFiltered.Where(a => (a.IsVisibleInCsp ?? false) == wantCsp);

        if (!string.IsNullOrEmpty(category?.CategoryName))
        {
            visibilityFiltered = visibilityFiltered.Where(a =>
                a.CategoryGroups?.Any(cg => 
                    cg.SelectedCategories?.Any(sc => sc.CategoryName == category.CategoryName) == true) == true);
        }

        if (!string.IsNullOrEmpty(category?.GroupName))
        {
            visibilityFiltered = visibilityFiltered.Where(a => 
                a.CategoryGroups?.Any(cg => cg.GroupName == category.GroupName) == true);
        }

        if (category?.ExcludedDataCategories?.Any() == true)
        {
            var excludedSet = new HashSet<string>(category.ExcludedDataCategories, StringComparer.OrdinalIgnoreCase);
            visibilityFiltered = visibilityFiltered.Where(a =>
                a.CategoryGroups == null || !a.CategoryGroups.Any(cg =>
                    cg.SelectedCategories?.Any(
                        sc => !string.IsNullOrEmpty(sc.CategoryName) && excludedSet.Contains(sc.CategoryName)) == true));
        }

        if (category?.ExcludedGroupNames?.Any() == true)
        {
            var excludedGroups = new HashSet<string>(category.ExcludedGroupNames, StringComparer.OrdinalIgnoreCase);
            visibilityFiltered = visibilityFiltered.Where(a =>
                a.CategoryGroups == null || !a.CategoryGroups.Any(cg =>
                    !string.IsNullOrEmpty(cg.GroupName) && excludedGroups.Contains(cg.GroupName)));
        }

        var records = visibilityFiltered.Select(a => new ArticleDto(a, locale)).ToList();

        return new()
        {
            FlyBird = records.Count > 0,
            Result = records,
            Memory = memory
        };
    }

    private async Task<Dictionary<string, KnowledgeArticleVisibilityDto>> LoadVisibilityByArticleIdAsync(
        IEnumerable<string> articleIds, 
        string locale)
    {
        var ids = articleIds.Distinct().ToArray();
        if (ids.Length == 0) 
            return [];

        var map = new Dictionary<string, KnowledgeArticleVisibilityDto>();
        foreach (var batch in ids.Chunk(VisibilityBatchSize))
        {
            var batchMap = await LoadVisibilityBatchByArticleIdAsync(batch, locale);
            foreach (var pair in batchMap)
            {
                map[pair.Key] = pair.Value;
            }
        }

        return map;
    }

    private async Task<List<PublishedArticleDto>> FetchPublishedArticles(string locale, DateTime since)
    {
        var articles = new List<PublishedArticleDto>();
        var visitedEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var endpoint = $"services/data/v57.0/support/knowledgeArticles" +
                       $"?pageSize=100&sort=LastPublishedDate&order=DESC";

        while (!string.IsNullOrWhiteSpace(endpoint) && visitedEndpoints.Add(endpoint))
        {
            var request = new SalesforceRequest(endpoint.TrimStart('/'), Method.Get, Creds);
            request.AddLocaleHeader(locale);

            var response = await Client.ExecuteWithErrorHandling<PublishedArticlesResponse>(request);
            if (response.Articles == null || response.Articles.Count == 0)
                break;

            articles
                .AddRange(response.Articles
                .Where(x => !string.IsNullOrWhiteSpace(x.Id) && x.LastPublishedDate >= since));
            
            if (response.Articles.Min(x => x.LastPublishedDate) < since)
                break;

            endpoint = response.NextPageUrl;
        }

        return articles;
    }

    private async Task<Dictionary<string, KnowledgeArticleVisibilityDto>> LoadVisibilityBatchByArticleIdAsync(
        IEnumerable<string> articleIds,
        string locale)
    {
        var ids = articleIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct()
            .ToArray();

        if (ids.Length == 0)
            return [];

        string q1 =
            $"SELECT KnowledgeArticleId, Id, IsVisibleInPkb, IsVisibleInCsp " +
            $"FROM KnowledgeArticleVersion " +
            $"WHERE PublishStatus = 'Online' AND Language = '{locale}' " +
            $"AND KnowledgeArticleId IN ({string.Join(",", ids.Select(x => $"'{x}'"))})";

        var req = new SalesforceRequest("services/data/v57.0/query", Method.Get, Creds);
        req.AddQueryParameter("q", q1);
        req.AddLocaleHeader(locale);

        var r1 = await Client.ExecuteWithErrorHandling<RecordWrapper<KnowledgeArticleVisibilityDto>>(req);
        var map = r1?.Records?
            .Where(x => !string.IsNullOrWhiteSpace(x.KnowledgeArticleId))
            .GroupBy(x => x.KnowledgeArticleId)
            .ToDictionary(g => g.Key, g => g.First()) ?? [];

        if (map.Count != 0)
            return map;

        string q2 =
            $"SELECT KnowledgeArticleId, Id, IsVisibleInPkb, IsVisibleInCsp " +
            $"FROM KnowledgeArticleVersion " +
            $"WHERE PublishStatus = 'Online' AND Language = '{locale}' " +
            $"AND Id IN ({string.Join(",", ids.Select(x => $"'{x}'"))})";

        var req2 = new SalesforceRequest("services/data/v57.0/query", Method.Get, Creds);
        req2.AddQueryParameter("q", q2);
        req2.AddLocaleHeader(locale);

        var r2 = await Client.ExecuteWithErrorHandling<RecordWrapper<KnowledgeArticleVisibilityDto>>(req2);
        return r2?.Records?
            .Where(x => !string.IsNullOrWhiteSpace(x.KnowledgeArticleId))
            .GroupBy(x => x.KnowledgeArticleId)
            .ToDictionary(g => g.Key, g => g.First()) ?? [];
    }
    
    private async Task<List<MasterArticleDto>> FetchMasterArticles(IEnumerable<string> articleIds)
    {
        string ids = string.Join(",", articleIds.Select(id => $"'{id}'"));
        if (string.IsNullOrEmpty(ids))
            return [];

        string query = $"""
                        SELECT 
                            FIELDS(ALL) 
                        FROM 
                            KnowledgeArticle 
                        WHERE 
                            Id IN ({ids}) AND 
                            IsDeleted = false
                        LIMIT 200
                        """;

        return await Client.ExecuteQuery<MasterArticleDto>(query);
    }
}
