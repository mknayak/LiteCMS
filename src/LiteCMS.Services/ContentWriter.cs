using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;
using LiteCMS.Schema;
using LiteCMS.Workflow;
using LiteCMS.Search;

namespace LiteCMS.Services;

internal sealed record LoadedSchema(ContentSchema Schema, SchemaVersion Version, SchemaDocument Doc);

/// <summary>
/// The single path every content write goes through: validate against the schema, zones and component
/// registry; check reference targets; save the version; rewrite reference rows; enqueue an outbox event.
/// </summary>
internal sealed class ContentWriter(CmsContext ctx, IStoreSession s)
{
    private Dictionary<string, LoadedSchema>? _components;

    public async Task<LoadedSchema> SchemaAsync(string schemaId, CancellationToken ct)
    {
        var schema = await s.Schemas.GetAsync(schemaId, ct) ?? throw CmsException.NotFound("Schema", schemaId);
        return await LoadAsync(schema, ct);
    }

    public async Task<LoadedSchema> ActiveSchemaAsync(string siteId, string key, CancellationToken ct, params SchemaKind[] kinds)
    {
        var schema = await s.Schemas.GetByKeyAsync(siteId, key, ct);
        if (schema is null || schema.Status == SchemaStatus.Draft || (kinds.Length > 0 && !kinds.Contains(schema.Kind)))
        {
            var available = (await s.Schemas.ListAsync(siteId, null, ct))
                .Where(x => x.Status == SchemaStatus.Active && (kinds.Length == 0 || kinds.Contains(x.Kind))).Select(x => x.Key);
            throw CmsException.Invalid(
                $"No active {string.Join("/", kinds.Select(k => k.ToString().ToLowerInvariant()))} schema '{key}' on this site.",
                $"Available: {string.Join(", ", available)}. If none fits, use request_schema to ask the site's developers.");
        }
        if (schema.Status == SchemaStatus.Deprecated)
            throw CmsException.Invalid($"Schema '{key}' is deprecated; new items can't use it.", "Pick another schema or ask a developer.");
        return await LoadAsync(schema, ct);
    }

    private async Task<LoadedSchema> LoadAsync(ContentSchema schema, CancellationToken ct)
    {
        if (schema.CurrentVersionId is null)
            throw CmsException.Invalid($"Schema '{schema.Key}' has not been promoted yet.", "A developer must run promote_schema first.");
        var version = await s.Schemas.GetVersionAsync(schema.CurrentVersionId, ct) ?? throw CmsException.NotFound("Schema version", schema.CurrentVersionId);
        return new LoadedSchema(schema, version, SchemaDocument.Parse(version.Json));
    }

    public async Task<Dictionary<string, LoadedSchema>> ComponentsAsync(string siteId, CancellationToken ct)
    {
        if (_components is not null) return _components;
        _components = new(StringComparer.Ordinal);
        foreach (var c in await s.Schemas.ListAsync(siteId, SchemaKind.Component, ct))
            if (c.Status != SchemaStatus.Draft && c.CurrentVersionId is not null)
                _components[c.Key] = await LoadAsync(c, ct);
        return _components;
    }

    public async Task<List<ValidationError>> ValidateAsync(Item item, LoadedSchema schema, JsonObject fields, CancellationToken ct)
    {
        var errors = ContentValidator.Validate(schema.Doc, fields);
        if (item.Kind == ItemKind.Page)
        {
            errors.AddRange(ContentValidator.ValidateZones(schema.Doc, fields));
            var components = await ComponentsAsync(item.SiteId, ct);
            foreach (var (zone, index, block) in Zones.Blocks(fields))
            {
                var path = $"$.zones.{zone}[{index}]";
                var type = block["type"]?.ToString() ?? "";
                if (!components.TryGetValue(type, out var comp))
                {
                    errors.Add(new(path, $"component '{type}' is not registered on this site; use request_schema to ask developers for it."));
                    continue;
                }
                if (block["variant"]?.ToString() is string variant && !comp.Doc.Variants.Contains(variant))
                    errors.Add(new(path + ".variant", comp.Doc.Variants.Count == 0
                        ? $"component '{type}' has one look; remove 'variant'."
                        : $"'{variant}' is not a variant of {type}; pick one of {string.Join(", ", comp.Doc.Variants)}."));
                if (block["inline"] is JsonObject inline)
                    errors.AddRange(ContentValidator.Validate(comp.Doc, inline).Select(e => e with { Path = path + ".inline" + e.Path[1..] }));
                else if (block["ref"]?.ToString() is string refId)
                {
                    var target = await s.Items.GetAsync(refId, ct);
                    var targetSchema = target?.SchemaId is null ? null : await s.Schemas.GetAsync(target.SchemaId, ct);
                    if (target is null || target.SiteId != item.SiteId) errors.Add(new(path + ".ref", $"item {refId} does not exist on this site."));
                    else if (target.ArchivedAt is not null) errors.Add(new(path + ".ref", $"item {refId} is archived."));
                    else if (targetSchema?.Key != type) errors.Add(new(path + ".ref", $"item {refId} is a {targetSchema?.Key ?? target.Kind.ToString()}, not a {type}."));
                }
            }
        }
        foreach (var r in ReferenceExtractor.Extract(fields).Where(r => !r.IsBlock))
        {
            var target = await s.Items.GetAsync(r.ToItemId, ct);
            if (target is null || target.SiteId != item.SiteId) errors.Add(new("$" + r.JsonPath.Replace('/', '.'), $"reference {r.ToItemId} does not exist on this site."));
            else if (target.Id == item.Id) errors.Add(new("$" + r.JsonPath.Replace('/', '.'), "an item can't reference itself."));
        }
        return errors;
    }

    /// <summary>Validates and saves a version. Throws with every problem listed if invalid.</summary>
    public async Task<List<DiffEntry>> SaveAsync(Item item, ItemVersion version, JsonObject fields, PageMeta? meta, bool isNew,
        LoadedSchema schema, CancellationToken ct)
    {
        var errors = await ValidateAsync(item, schema, fields, ct);
        if (errors.Count > 0)
            throw CmsException.Invalid($"{errors.Count} validation problem(s); nothing was saved.",
                "Fix the listed fields and try again (get_schema shows every field).", errors.Select(e => e.ToString()).Take(30).ToList());

        var before = isNew && version.BasedOnVersionId is null ? new JsonObject() : Snapshot(version);
        version.Fields = fields.ToJsonString();
        version.BlockHashes = LiteCMS.Workflow.ChangeClassifier.BlockHashes(fields).ToJsonString();
        if (meta is not null) version.Meta = meta.ToJson();
        version.SchemaVersionId = schema.Version.Id;
        version.ContentHash = Json.Hash(Json.Canonical(new JsonObject { ["f"] = fields.DeepClone(), ["m"] = Json.ParseObject(version.Meta) }));
        version.UpdatedAt = ctx.Clock.UtcNow;
        if (isNew)
        {
            version.CreatedAt = ctx.Clock.UtcNow;
            await s.Versions.AddAsync(version, ct);
            await s.Versions.AddEventAsync(new VersionEvent { VersionId = version.Id, ToState = VersionState.Draft, ActorUserId = version.CreatedBy, At = ctx.Clock.UtcNow }, ct);
            item.LatestVersionId = version.Id;
            await s.Items.UpdateAsync(item, ct);
        }
        else await s.Versions.UpdateAsync(version, ct);

        await WriteReferencesAsync(item, version, fields, ct);
        await s.Outbox.EnqueueAsync(OutboxKinds.VersionSaved,
            JsonSerializer.Serialize(new { version_id = version.Id, item_id = item.Id, site_id = item.SiteId }), ct);
        return JsonDiff.Compute(before, Snapshot(version));
    }

    public async Task WriteReferencesAsync(Item item, ItemVersion version, JsonObject fields, CancellationToken ct)
    {
        var found = ReferenceExtractor.Extract(fields);
        var targets = (await s.Items.GetManyAsync(found.Select(f => f.ToItemId), ct)).ToDictionary(t => t.Id);
        var refs = found.Where(f => targets.ContainsKey(f.ToItemId)).Select(f => new ItemReference(
            version.Id, item.Id, f.JsonPath, f.ToItemId, f.PinnedVersionId,
            f.IsBlock ? RefKind.Block : targets[f.ToItemId].Kind == ItemKind.Media ? RefKind.Media : RefKind.Link)).ToList();
        await s.References.ReplaceForVersionAsync(version.Id, refs, ct);
    }

    private static JsonObject Snapshot(ItemVersion v) =>
        new() { ["fields"] = Json.ParseObject(v.Fields), ["meta"] = Json.ParseObject(v.Meta) };

    /// <summary>
    /// The editable draft of an item. Drafts are edited in place until submitted; editing published or
    /// approved content starts a new draft based on the latest version.
    /// </summary>
    public async Task<(ItemVersion Draft, bool IsNew)> EnsureDraftAsync(CallerContext caller, Item item, CancellationToken ct)
    {
        if (item.ArchivedAt is not null) throw CmsException.Conflict("This item is archived.", "Ask an approver to restore it with rollback.");
        if (item.Kind == ItemKind.Folder) throw CmsException.Invalid("Folders have no content to edit.");
        var latest = item.LatestVersionId is null ? null : await s.Versions.GetAsync(item.LatestVersionId, ct);
        if (latest is not null && latest.State == VersionState.Draft) return (latest, false);
        if (latest is not null && latest.State == VersionState.PendingApproval)
            throw CmsException.Conflict("This item has a version pending approval.",
                "Use withdraw_submission to pull it back to draft, edit, then submit again.");
        if (latest is not null && latest.State == VersionState.InReview)
            throw CmsException.Conflict("This item is in AI review right now.",
                "Wait for the result (get_review), or use withdraw_submission to pull it back to draft and edit.");
        var all = await s.Versions.ListByItemAsync(item.Id, ct);
        var draft = new ItemVersion
        {
            ItemId = item.Id, SiteId = item.SiteId, VersionNo = all.Count == 0 ? 1 : all.Max(v => v.VersionNo) + 1,
            Locale = latest?.Locale ?? "en", Fields = latest?.Fields ?? "{}", Meta = latest?.Meta ?? "{}",
            BasedOnVersionId = latest?.Id, State = VersionState.Draft, CreatedBy = caller.UserId,
            Brief = latest?.Brief ?? "{}", // a returned or published version's brief carries into the next draft
        };
        return (draft, true);
    }

    /// <summary>Applies a change to the item's draft, creating the draft if needed.</summary>
    public async Task<WriteResult<VersionSummary>> EditAsync(CallerContext caller, Item item, string action,
        Func<JsonObject, PageMeta, (JsonObject Fields, PageMeta Meta, string Summary)> change, WriteOptions opts, CancellationToken ct)
    {
        caller.Require(item.SiteId, Permission.EditContent);
        var (draft, isNew) = await EnsureDraftAsync(caller, item, ct);
        if (item.SchemaId is null) throw CmsException.Invalid("This item has no schema.");
        var schema = await SchemaAsync(item.SchemaId, ct);
        var (fields, meta, summary) = change(Json.ParseObject(draft.Fields), PageMeta.Parse(draft.Meta));
        var diff = await SaveAsync(item, draft, fields, meta, isNew, schema, ct);
        if (!isNew) await s.Items.UpdateAsync(item, ct); // the change may rename the item (e.g. a page title)
        await Audit.WriteAsync(s, ctx, caller, action, summary, item.SiteId, item.Id, draft.Id, diff, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<VersionSummary>(summary + (isNew ? $" New draft v{draft.VersionNo} created." : ""), opts.DryRun, Shape.Version(draft), diff);
    }
}

public enum Severity { Error, Warning, Info }

public sealed record CheckFinding(string Check, Severity Severity, string Message, string? Path = null);

/// <summary>The checks an approver will see, run on demand (check_draft), on submit and on approve.</summary>
internal static partial class DraftChecks
{
    public static async Task<List<CheckFinding>> RunAsync(CmsContext ctx, IStoreSession s, CallerContext caller, Item item, ItemVersion version, bool strict, CancellationToken ct)
    {
        var findings = new List<CheckFinding>();
        var writer = new ContentWriter(ctx, s);
        var fields = Json.ParseObject(version.Fields);
        var meta = PageMeta.Parse(version.Meta);

        // Schema validity
        if (item.SchemaId is not null)
        {
            try
            {
                var schema = await writer.SchemaAsync(item.SchemaId, ct);
                foreach (var e in await writer.ValidateAsync(item, schema, fields, ct))
                    findings.Add(new("schema", Severity.Error, e.Message, e.Path));
            }
            catch (CmsException ex) { findings.Add(new("schema", Severity.Error, ex.Message)); }
        }

        // Links: every reference must point at published content before it can reach visitors.
        foreach (var r in ReferenceExtractor.Extract(fields))
        {
            var target = await s.Items.GetAsync(r.ToItemId, ct);
            var path = "$" + r.JsonPath.Replace('/', '.');
            if (target is null) findings.Add(new("links", Severity.Error, $"Reference {r.ToItemId} points at nothing.", path));
            else if (target.ArchivedAt is not null) findings.Add(new("links", Severity.Error, $"Reference to '{target.Name}' points at an archived item.", path));
            else if (target.LiveVersionId is null && r.PinnedVersionId is null)
                findings.Add(new("links", strict ? Severity.Error : Severity.Warning,
                    $"'{target.Name}' ({target.Path}) is not published yet; publish it first or together with this.", path));
        }

        // SEO
        if (item.Kind == ItemKind.Page)
        {
            if (string.IsNullOrWhiteSpace(meta.Title)) findings.Add(new("seo", Severity.Error, "Page title is missing.", "meta.title"));
            else if (meta.Title!.Length > 60) findings.Add(new("seo", Severity.Warning, $"Title is {meta.Title.Length} characters; aim for 60 or fewer.", "meta.title"));
            if (string.IsNullOrWhiteSpace(meta.Description)) findings.Add(new("seo", Severity.Warning, "Meta description is missing.", "meta.description"));
            else if (meta.Description!.Length > 160) findings.Add(new("seo", Severity.Warning, $"Meta description is {meta.Description.Length} characters; limit is 160.", "meta.description"));
        }

        // Accessibility: images without alt text, skipped heading levels.
        await ImagesWithoutAlt(s, fields, "$", findings, ct);
        foreach (var (path, text) in Strings(fields, "$"))
        {
            var levels = HeadingRegex().Matches(text).Select(m => m.Groups[1].Length).ToList();
            for (var i = 1; i < levels.Count; i++)
                if (levels[i] > levels[i - 1] + 1)
                {
                    findings.Add(new("accessibility", Severity.Warning, $"Heading levels skip from H{levels[i - 1]} to H{levels[i]}.", path));
                    break;
                }
        }

        // Brand and policy
        var site = await s.Sites.GetAsync(item.SiteId, ct);
        var banned = (Json.ParseObject(site?.Settings)["policy"]?["banned_terms"] as JsonArray)?.Select(t => t?.ToString()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList() ?? [];
        if (banned.Count > 0)
        {
            var all = Strings(fields, "$").Append(("meta.title", meta.Title ?? "")).Append(("meta.description", meta.Description ?? ""));
            foreach (var (path, text) in all)
                foreach (var term in banned)
                    if (Regex.IsMatch(text, $@"\b{Regex.Escape(term!)}\b", RegexOptions.IgnoreCase))
                        findings.Add(new("policy", Severity.Warning, $"Uses the banned term \"{term}\".", path));
        }
        // Duplicates: near-duplicates the caller may see (embeddings when available, trigram otherwise).
        var probe = DuplicateProbe(item, meta, fields);
        if (probe.Length >= 20)
        {
            try
            {
                var scope = await Authoring.Scopes.ForAsync(s, caller, ct);
                scope = scope with { SiteIds = scope.SiteIds.Where(x => x == item.SiteId).ToList() };
                var schemaKey = item.SchemaId is null ? null : (await s.Schemas.GetAsync(item.SchemaId, ct))?.Key;
                var similar = await ctx.Similar.FindSimilarAsync(scope, new SimilarQuery(probe, schemaKey, item.Kind, item.Id, 3), ct);
                foreach (var hit in similar)
                {
                    var threshold = hit.Method == "embedding" ? ctx.Options.DuplicateThreshold : ctx.Options.DuplicateThresholdTrigram;
                    if (hit.Similarity < threshold) continue;
                    var where = Paths.TreePathToUrl(hit.Hit.Path) ?? hit.Hit.Path;
                    findings.Add(new("duplicates", Severity.Warning,
                        $"{Math.Round(hit.Similarity * 100)}% similar to an existing {(hit.Hit.Kind == ItemKind.Page ? "page" : "item")} at {where} (\"{hit.Hit.Title}\"). Reuse or link it instead?"));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                findings.Add(new("duplicates", Severity.Info, "Duplicate check unavailable: " + ex.Message));
            }
        }
        return findings;
    }

    /// <summary>Records a check run so approvers see what the checks said at submission (gate: checks run on every submission).</summary>
    public static Task RecordAsync(CmsContext ctx, IStoreSession s, ItemVersion version, string trigger, IReadOnlyList<CheckFinding> findings, CancellationToken ct) =>
        s.CheckRuns.AddAsync(new CheckRun
        {
            VersionId = version.Id, Trigger = trigger, At = ctx.Clock.UtcNow,
            Errors = findings.Count(f => f.Severity == Severity.Error), Warnings = findings.Count(f => f.Severity == Severity.Warning),
            Findings = JsonSerializer.Serialize(findings, Json.Options),
        }, ct);

    /// <summary>The text compared for near-duplicates: title, description and the first strings of the content.</summary>
    public static string DuplicateProbe(Item item, PageMeta meta, JsonObject fields)
    {
        var parts = new List<string> { meta.Title ?? item.Name };
        if (!string.IsNullOrWhiteSpace(meta.Description)) parts.Add(meta.Description!);
        foreach (var (_, text) in Strings(fields, "$"))
        {
            if (text.StartsWith("http", StringComparison.OrdinalIgnoreCase) || text.Length < 3) continue;
            parts.Add(Chunker.StripMarkup(text));
            if (parts.Sum(p => p.Length) > 600) break;
        }
        var probe = string.Join(" ", parts);
        return probe.Length > 800 ? probe[..800] : probe;
    }

    private static async Task ImagesWithoutAlt(IStoreSession s, JsonNode? node, string path, List<CheckFinding> findings, CancellationToken ct)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["ref"]?.ToString() is string id && o["alt"] is null)
                {
                    var target = await s.Items.GetAsync(id, ct);
                    if (target?.Kind == ItemKind.Media && target.LatestVersionId is not null)
                    {
                        var v = await s.Versions.GetAsync(target.LiveVersionId ?? target.LatestVersionId, ct);
                        if (string.IsNullOrWhiteSpace(Json.ParseObject(v?.Fields)["alt"]?.ToString()))
                            findings.Add(new("accessibility", Severity.Warning, $"Image '{target.Name}' has no alt text.", path));
                    }
                }
                else if (o["url"] is not null && o.ContainsKey("alt") && string.IsNullOrWhiteSpace(o["alt"]?.ToString()))
                    findings.Add(new("accessibility", Severity.Warning, "Image without alt text.", path));
                foreach (var (k, v) in o) await ImagesWithoutAlt(s, v, $"{path}.{k}", findings, ct);
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++) await ImagesWithoutAlt(s, a[i], $"{path}[{i}]", findings, ct);
                break;
        }
    }

    private static IEnumerable<(string Path, string Text)> Strings(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (k, v) in o) foreach (var x in Strings(v, $"{path}.{k}")) yield return x;
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++) foreach (var x in Strings(a[i], $"{path}[{i}]")) yield return x;
                break;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                yield return (path, v.GetValue<string>());
                break;
        }
    }

    [GeneratedRegex(@"(?m)^(#{1,6})\s")] private static partial Regex HeadingRegex();
}
