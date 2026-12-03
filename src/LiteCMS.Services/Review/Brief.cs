using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;
using LiteCMS.Workflow;

namespace LiteCMS.Services.Review;

/// <summary>
/// What the author asked for, written down so intent can be scored. Stored on the version (item_version.brief) and versioned with it;
/// a new draft starts with the previous version's brief.
/// </summary>
public sealed record ContentBrief
{
    [JsonPropertyName("audience")] public string? Audience { get; init; }
    /// <summary>What the reader should know or do after reading.</summary>
    [JsonPropertyName("purpose")] public string? Purpose { get; init; }
    [JsonPropertyName("key_points")] public IReadOnlyList<string>? KeyPoints { get; init; }
    [JsonPropertyName("call_to_action")] public string? CallToAction { get; init; }
    /// <summary>Length and format expectations, e.g. "about 600 words, scannable".</summary>
    [JsonPropertyName("length_and_format")] public string? LengthAndFormat { get; init; }
    /// <summary>Approved source documents for factual claims: item ids, /data paths or page URLs on this site.</summary>
    [JsonPropertyName("sources")] public IReadOnlyList<string>? Sources { get; init; }
    [JsonPropertyName("embargo_until")] public DateTimeOffset? EmbargoUntil { get; init; }
    [JsonPropertyName("expires_at")] public DateTimeOffset? ExpiresAt { get; init; }

    private static readonly JsonSerializerOptions Opts = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static ContentBrief Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<ContentBrief>(json, Opts) ?? new(); } catch (JsonException) { return new(); }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Opts);

    public bool IsEmpty => string.IsNullOrWhiteSpace(Purpose) && (KeyPoints is null || KeyPoints.Count == 0) && string.IsNullOrWhiteSpace(Audience)
                           && string.IsNullOrWhiteSpace(CallToAction) && (Sources is null || Sources.Count == 0);

    /// <summary>What must be filled in before agents can score intent.</summary>
    public IReadOnlyList<string> MissingForReview()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Purpose)) missing.Add("purpose (what the reader should know or do)");
        if (KeyPoints is null || KeyPoints.Count(k => !string.IsNullOrWhiteSpace(k)) == 0) missing.Add("key_points (at least one)");
        return missing;
    }

    /// <summary>RFC 7386 merge: fields in the patch replace, null deletes, arrays replace whole.</summary>
    public static ContentBrief Merge(string? currentJson, JsonObject patch)
    {
        var current = Json.ParseObject(string.IsNullOrWhiteSpace(currentJson) ? "{}" : currentJson);
        JsonMerge.Apply(current, patch);
        var merged = Parse(current.ToJsonString());
        // Normalise: trim, drop empty list entries.
        return merged with
        {
            KeyPoints = merged.KeyPoints?.Select(k => k.Trim()).Where(k => k.Length > 0).ToList(),
            Sources = merged.Sources?.Select(k => k.Trim()).Where(k => k.Length > 0).ToList(),
        };
    }
}

public sealed record SetBriefInput(string Item, JsonObject Brief, string? Site = null);
public sealed record BriefResult(string ItemId, string VersionId, int VersionNo, ContentBrief Brief, IReadOnlyList<string> MissingForReview);

/// <summary>set_brief: records what the author asked for. Editing a submitted or published item starts a new draft, like any edit.</summary>
public sealed class SetBrief(CmsContext ctx)
{
    public async Task<WriteResult<BriefResult>> ExecuteAsync(CallerContext caller, SetBriefInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        var writer = new ContentWriter(ctx, s);
        var (draft, isNew) = await writer.EnsureDraftAsync(caller, item, ct);
        var brief = ContentBrief.Merge(draft.Brief, input.Brief);
        var before = Json.ParseObject(draft.Brief);
        draft.Brief = brief.ToJson();
        if (isNew)
        {
            if (item.SchemaId is null) throw CmsException.Invalid("This item has no schema.");
            var schema = await writer.SchemaAsync(item.SchemaId, ct);
            await writer.SaveAsync(item, draft, Json.ParseObject(draft.Fields), PageMeta.Parse(draft.Meta), true, schema, ct);
        }
        else
        {
            draft.UpdatedAt = ctx.Clock.UtcNow;
            await s.Versions.UpdateAsync(draft, ct);
        }
        var diff = JsonDiff.Compute(new JsonObject { ["brief"] = before }, new JsonObject { ["brief"] = Json.ParseObject(draft.Brief) });
        var summary = $"Brief saved on v{draft.VersionNo} of {item.Path}." + (isNew ? $" New draft v{draft.VersionNo} created." : "");
        await Audit.WriteAsync(s, ctx, caller, "set_brief", summary, item.SiteId, item.Id, draft.Id, diff, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<BriefResult>(summary, opts.DryRun, new BriefResult(item.Id, draft.Id, draft.VersionNo, brief, brief.MissingForReview()), diff);
    }
}

/// <summary>The hash a review is bound to: the version's content plus its brief.</summary>
public static class ReviewHash
{
    public static string For(ItemVersion v) => Json.Hash($"{v.ContentHash}|{Json.Canonical(Json.ParseObject(string.IsNullOrWhiteSpace(v.Brief) ? "{}" : v.Brief))}");
}
