using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Repository;
using LiteCMS.Schema;
using LiteCMS.Services.Review;

namespace LiteCMS.Services.Schemas;

public sealed record SaveSchemaInput(string? Site, string Key, string Name, string Kind, JsonObject Json);
public sealed record SchemaImpact(bool Breaking, IReadOnlyList<string> Changes, int ItemsUsingSchema);
public sealed record SavedSchema(string SchemaId, string Key, string VersionId, int VersionNo, string Status, SchemaImpact Impact, JsonObject Outline);

/// <summary>
/// save_schema_draft: saves a JSON Schema the AI client drafted (Developer only). New schemas start as Draft;
/// an existing schema gets a new unpromoted version. Shows the impact against the current version.
/// </summary>
public sealed class SaveSchemaDraft(CmsContext ctx)
{
    public async Task<WriteResult<SavedSchema>> ExecuteAsync(CallerContext caller, SaveSchemaInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        Site? site = null;
        if (input.Site is null) caller.RequireGlobal(Permission.ManageSchemas);
        else site = await Load.SiteAsync(s, caller, input.Site, Permission.ManageSchemas, ct);
        if (!System.Text.RegularExpressions.Regex.IsMatch(input.Key, "^[A-Z][A-Za-z0-9]{1,63}$"))
            throw CmsException.Invalid($"Schema key '{input.Key}' is not valid.", "Use PascalCase letters and digits, e.g. LandingPage, Carousel.");
        var kind = Enum.TryParse<SchemaKind>(input.Kind, true, out var k) ? k : throw CmsException.Invalid($"Unknown kind '{input.Kind}'.", "Use page, content, component or media.");
        var source = input.Json;
        if (SchemaExtension.BaseKey(source) is string baseKey)
        {
            if (site is null) throw CmsException.Invalid("Only site schemas can use x-extends.", "Global schemas are the bases sites extend.");
            var (baseSchema, baseVersion) = await SchemaAccess.GlobalBaseAsync(s, baseKey, kind, ct);
            source = SchemaExtension.Flatten(SchemaExtension.Own(source), Json.ParseObject(baseVersion.Json), baseSchema.Key, baseVersion.VersionNo);
        }
        var json = source.ToJsonString();
        var doc = SchemaDocument.Parse(json); // lints; throws with every problem listed
        if (kind != SchemaKind.Page && doc.Zones.Count > 0) throw CmsException.Invalid("Only page schemas can declare x-zones.");

        var now = ctx.Clock.UtcNow;
        // GetByKeyAsync falls back to global schemas; "" matches no site, so it finds only a global one.
        var schema = await s.Schemas.GetByKeyAsync(site?.Id ?? "", input.Key, ct);
        if (schema is not null && site is not null && schema.SiteId is null)
            throw CmsException.Conflict($"'{input.Key}' is a global schema.", "Sites can extend global schemas, not change them: pick a new key.");

        SchemaImpact impact;
        SchemaVersion version;
        if (schema is null)
        {
            schema = new ContentSchema { SiteId = site?.Id, Key = input.Key, Name = input.Name, Kind = kind, Status = SchemaStatus.Draft, CreatedAt = now };
            await s.Schemas.AddAsync(schema, ct);
            version = new SchemaVersion { SchemaId = schema.Id, VersionNo = 1, Json = json, CreatedBy = caller.UserId, CreatedAt = now };
            await s.Schemas.AddVersionAsync(version, ct);
            impact = new SchemaImpact(false, ["New schema."], 0);
        }
        else
        {
            if (schema.Kind != kind) throw CmsException.Conflict($"'{input.Key}' is a {schema.Kind} schema; its kind can't change.");
            schema.Name = input.Name;
            await s.Schemas.UpdateAsync(schema, ct);
            var latest = await s.Schemas.GetLatestVersionAsync(schema.Id, ct);
            var current = schema.CurrentVersionId is null ? null : await s.Schemas.GetVersionAsync(schema.CurrentVersionId, ct);
            if (latest is not null && !latest.IsPromoted)
            {
                version = latest;
                version.Json = json;
                await s.Schemas.UpdateVersionAsync(version, ct);
            }
            else
            {
                version = new SchemaVersion { SchemaId = schema.Id, VersionNo = (latest?.VersionNo ?? 0) + 1, Json = json, CreatedBy = caller.UserId, CreatedAt = now };
                await s.Schemas.AddVersionAsync(version, ct);
            }
            impact = await SchemaCompatibility.AnalyseAsync(s, schema, current is null ? null : SchemaDocument.Parse(current.Json), doc, ct);
        }
        var summary = $"Saved {kind.ToString().ToLowerInvariant()} schema {input.Key} v{version.VersionNo} (unpromoted){(impact.Breaking ? " — BREAKING change" : "")}.";
        await Audit.WriteAsync(s, ctx, caller, "save_schema_draft", summary, site?.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<SavedSchema>(summary, opts.DryRun,
            new SavedSchema(schema.Id, schema.Key, version.Id, version.VersionNo, schema.Status.ToString().ToLowerInvariant(), impact, doc.Outline()));
    }
}

public sealed record PromoteSchemaInput(string? Site, string Key, bool AcceptBreaking = false);

/// <summary>
/// promote_schema: Draft → Active. Promoted versions are immutable. Breaking changes need accept_breaking
/// (existing items keep validating against the version they were saved with until edited).
/// </summary>
public sealed class PromoteSchema(CmsContext ctx)
{
    public async Task<WriteResult<SavedSchema>> ExecuteAsync(CallerContext caller, PromoteSchemaInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (schema, site) = await SchemaAccess.LoadAsync(s, caller, input.Site, input.Key, ct);
        var latest = await s.Schemas.GetLatestVersionAsync(schema.Id, ct) ?? throw CmsException.Invalid("Schema has no versions.");
        if (latest.IsPromoted) throw CmsException.Conflict($"{schema.Key} v{latest.VersionNo} is already promoted.", "Save a new draft first.");
        var doc = SchemaDocument.Parse(latest.Json);
        var current = schema.CurrentVersionId is null ? null : await s.Schemas.GetVersionAsync(schema.CurrentVersionId, ct);
        var impact = await SchemaCompatibility.AnalyseAsync(s, schema, current is null ? null : SchemaDocument.Parse(current.Json), doc, ct);
        if (impact.Breaking && impact.ItemsUsingSchema > 0 && !input.AcceptBreaking)
            throw CmsException.Conflict($"This is a breaking change affecting {impact.ItemsUsingSchema} item(s): {string.Join("; ", impact.Changes)}",
                "Make it backward compatible, or promote with accept_breaking once you have a plan to fix affected items (migrations arrive in Phase 2).");
        latest.PromotedBy = caller.UserId;
        latest.PromotedAt = ctx.Clock.UtcNow;
        await s.Schemas.UpdateVersionAsync(latest, ct);
        schema.CurrentVersionId = latest.Id;
        if (schema.Status == SchemaStatus.Draft) schema.Status = SchemaStatus.Active;
        await s.Schemas.UpdateAsync(schema, ct);
        var summary = $"Promoted {schema.Key} v{latest.VersionNo}; it is now {schema.Status.ToString().ToLowerInvariant()}.";
        if (schema.SiteId is null)
        {
            var rolled = await SchemaAccess.RollOutGlobalAsync(s, ctx, caller, schema, latest, ct);
            if (rolled.Count > 0) summary += $" Rolled out to {rolled.Count} site schema(s) that extend it: {string.Join(", ", rolled)}.";
        }
        await Audit.WriteAsync(s, ctx, caller, "promote_schema", summary, site?.Id, ct: ct);
        if (site is not null)
            await Webhooks.WebhookQueue.EnqueueAsync(s, ctx.Clock, site.Id, WebhookEvents.SchemaPromoted,
                new JsonObject { ["key"] = schema.Key, ["version"] = latest.VersionNo, ["kind"] = schema.Kind.ToString().ToLowerInvariant(), ["breaking"] = impact.Breaking }, ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<SavedSchema>(summary, opts.DryRun,
            new SavedSchema(schema.Id, schema.Key, latest.Id, latest.VersionNo, schema.Status.ToString().ToLowerInvariant(), impact, doc.Outline()));
    }
}

/// <summary>deprecate_schema: blocks new items while existing ones stay published and editable.</summary>
public sealed class DeprecateSchema(CmsContext ctx)
{
    public async Task<WriteResult<string>> ExecuteAsync(CallerContext caller, string? site, string key, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (schema, st) = await SchemaAccess.LoadAsync(s, caller, site, key, ct);
        schema.Status = SchemaStatus.Deprecated;
        await s.Schemas.UpdateAsync(schema, ct);
        var summary = $"Deprecated {schema.Key}: no new items; existing items are unaffected.";
        await Audit.WriteAsync(s, ctx, caller, "deprecate_schema", summary, st?.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<string>(summary, opts.DryRun, schema.Id);
    }
}

/// <summary>schema_requests: lists and resolves requests authors filed with request_schema.</summary>
public sealed class SchemaRequests(CmsContext ctx)
{
    public async Task<IReadOnlyList<SchemaRequest>> ListAsync(CallerContext caller, string site, bool openOnly = true, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageSchemas, ct);
        return await s.SchemaRequests.ListAsync(st.Id, openOnly ? SchemaRequestStatus.Open : null, ct);
    }

    public async Task<WriteResult<SchemaRequest>> ResolveAsync(CallerContext caller, string requestId, bool declined, string resolution, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var req = await s.SchemaRequests.GetAsync(requestId, ct) ?? throw CmsException.NotFound("Schema request", requestId);
        caller.Require(req.SiteId, Permission.ManageSchemas);
        req.Status = declined ? SchemaRequestStatus.Declined : SchemaRequestStatus.Resolved;
        req.Resolution = resolution;
        await s.SchemaRequests.UpdateAsync(req, ct);
        var summary = $"{(declined ? "Declined" : "Resolved")} schema request {req.Id}: {resolution}";
        await Audit.WriteAsync(s, ctx, caller, "schema_requests", summary, req.SiteId, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<SchemaRequest>(summary, opts.DryRun, req);
    }
}

/// <summary>republish_site: recompiles every live page and item of a site (e.g. after a schema or renderer change).</summary>
public sealed class RepublishSite(CmsContext ctx)
{
    public async Task<WriteResult<PublishOutcome>> ExecuteAsync(CallerContext caller, string site, CancellationToken ct = default)
    {
        Site st;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            st = await Load.SiteAsync(s, site, ct);
            if (!caller.Has(st.Id, Permission.ManageSchemas) && !caller.Has(st.Id, Permission.Publish))
                throw CmsException.Forbidden("Republishing a site needs the Developer or Approver role.");
            await Audit.WriteAsync(s, ctx, caller, "republish_site", $"Full republish of {st.Key}.", st.Id, ct: ct);
            await s.CommitAsync(ct);
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var job = await ctx.Publisher.PublishAsync(new PublishRequest(st.Id, [], true, caller.UserId), ct);
        var labels = new[] { $"{st.Key} (full rebuild)" };
        return new WriteResult<PublishOutcome>(PublishFlow.Describe(job, labels, sw), false, PublishFlow.Outcome(job, labels, sw));
    }
}

internal static class SchemaAccess
{
    public static async Task<(ContentSchema Schema, SchemaVersion Version)> GlobalBaseAsync(IStoreSession s, string key, SchemaKind kind, CancellationToken ct)
    {
        var b = await s.Schemas.GetByKeyAsync("", key, ct);
        if (b is null || b.SiteId is not null) throw CmsException.Invalid($"x-extends: there is no global schema '{key}'.", "Extend a global schema (list_schemas shows scope).");
        if (b.Kind != kind) throw CmsException.Invalid($"x-extends: '{key}' is a {b.Kind.ToString().ToLowerInvariant()} schema, not {kind.ToString().ToLowerInvariant()}.");
        if (b.CurrentVersionId is null) throw CmsException.Invalid($"x-extends: '{key}' has not been promoted yet.");
        var v = await s.Schemas.GetVersionAsync(b.CurrentVersionId, ct) ?? throw CmsException.NotFound("Schema version", b.CurrentVersionId);
        return (b, v);
    }

    /// <summary>
    /// A promoted global schema flows into every site schema that extends it: each gets a new promoted version
    /// (the site's own part re-applied). Sites whose additions now clash are skipped and listed for their developers.
    /// </summary>
    public static async Task<List<string>> RollOutGlobalAsync(IStoreSession s, CmsContext ctx, CallerContext caller, ContentSchema global, SchemaVersion baseVersion, CancellationToken ct)
    {
        var rolled = new List<string>();
        foreach (var site in await s.Sites.ListAsync(ct))
            foreach (var sc in await s.Schemas.ListAsync(site.Id, global.Kind, ct))
            {
                if (sc.SiteId != site.Id || sc.CurrentVersionId is null) continue;
                var current = await s.Schemas.GetVersionAsync(sc.CurrentVersionId, ct);
                if (current is null) continue;
                var json = Json.ParseObject(current.Json);
                if (SchemaExtension.BaseKey(json) != global.Key) continue;
                JsonObject merged;
                try { merged = SchemaExtension.Flatten(SchemaExtension.Own(json), Json.ParseObject(baseVersion.Json), global.Key, baseVersion.VersionNo); }
                catch (CmsException) { rolled.Add($"{site.Key}/{sc.Key} (skipped: its additions clash; a developer must re-save it)"); continue; }
                var latest = await s.Schemas.GetLatestVersionAsync(sc.Id, ct);
                var v = new SchemaVersion
                {
                    SchemaId = sc.Id, VersionNo = (latest?.VersionNo ?? current.VersionNo) + 1, Json = merged.ToJsonString(), CreatedBy = caller.UserId,
                    CreatedAt = ctx.Clock.UtcNow, PromotedBy = caller.UserId, PromotedAt = ctx.Clock.UtcNow,
                };
                await s.Schemas.AddVersionAsync(v, ct);
                sc.CurrentVersionId = v.Id;
                await s.Schemas.UpdateAsync(sc, ct);
                rolled.Add($"{site.Key}/{sc.Key} v{v.VersionNo}");
            }
        return rolled;
    }

    public static async Task<(ContentSchema Schema, Site? Site)> LoadAsync(IStoreSession s, CallerContext caller, string? site, string key, CancellationToken ct)
    {
        if (site is null)
        {
            caller.RequireGlobal(Permission.ManageSchemas);
            if (await s.Schemas.GetByKeyAsync("", key, ct) is { SiteId: null } g) return (g, null);
            throw CmsException.NotFound("Global schema", key);
        }
        var siteObj = await Load.SiteAsync(s, caller, site, Permission.ManageSchemas, ct);
        var schema = await s.Schemas.GetByKeyAsync(siteObj.Id, key, ct) ?? throw CmsException.NotFound("Schema", key, "list_schemas shows what exists.");
        if (schema.SiteId is null) caller.RequireGlobal(Permission.ManageSchemas);
        return (schema, siteObj);
    }
}

internal static class SchemaCompatibility
{
    /// <summary>Breaking: removed field, new required field, changed type, removed zone or component from an allow-list, lower max.</summary>
    public static async Task<SchemaImpact> AnalyseAsync(IStoreSession s, ContentSchema schema, SchemaDocument? before, SchemaDocument after, CancellationToken ct)
    {
        var changes = new List<string>();
        var breaking = false;
        if (before is null) return new SchemaImpact(false, ["First version."], 0);

        var bProps = before.Root["properties"] as JsonObject ?? new JsonObject();
        var aProps = after.Root["properties"] as JsonObject ?? new JsonObject();
        var bReq = (before.Root["required"] as JsonArray)?.Select(x => x!.ToString()).ToHashSet() ?? [];
        var aReq = (after.Root["required"] as JsonArray)?.Select(x => x!.ToString()).ToHashSet() ?? [];
        foreach (var (name, node) in bProps)
        {
            if (!aProps.ContainsKey(name)) { changes.Add($"removed field '{name}'"); breaking = true; continue; }
            var bt = node?["type"]?.ToString() ?? (node?["x-ref"] is null ? null : "ref");
            var at = aProps[name]?["type"]?.ToString() ?? (aProps[name]?["x-ref"] is null ? null : "ref");
            if (bt != at) { changes.Add($"field '{name}' changed type {bt} → {at}"); breaking = true; }
        }
        foreach (var (name, _) in aProps)
            if (!bProps.ContainsKey(name)) changes.Add($"added field '{name}'" + (aReq.Contains(name) ? " (required)" : ""));
        foreach (var r in aReq.Except(bReq))
            if (bProps.ContainsKey(r) || aReq.Contains(r)) { changes.Add($"'{r}' is now required"); breaking = true; }
        foreach (var (zone, rule) in before.Zones)
        {
            if (!after.Zones.TryGetValue(zone, out var nr)) { changes.Add($"removed zone '{zone}'"); breaking = true; continue; }
            foreach (var c in rule.Allow.Except(nr.Allow)) { changes.Add($"zone '{zone}' no longer allows {c}"); breaking = true; }
            foreach (var c in nr.Allow.Except(rule.Allow)) changes.Add($"zone '{zone}' now allows {c}");
            if (nr.Max < rule.Max) { changes.Add($"zone '{zone}' max lowered {rule.Max} → {nr.Max}"); breaking = true; }
        }
        foreach (var zone in after.Zones.Keys.Except(before.Zones.Keys)) changes.Add($"added zone '{zone}'");
        if (changes.Count == 0) changes.Add("No structural changes.");

        var count = 0;
        var schemaOfVersion = new Dictionary<string, string?>();
        foreach (var site in await s.Sites.ListAsync(ct))
        {
            if (schema.SiteId is not null && schema.SiteId != site.Id) continue;
            foreach (var v in await s.Versions.QueryAsync(new VersionQuery(site.Id, Take: 10_000), ct))
            {
                if (v.State == VersionState.Archived || v.SchemaVersionId is null) continue;
                if (!schemaOfVersion.TryGetValue(v.SchemaVersionId, out var sid))
                    schemaOfVersion[v.SchemaVersionId] = sid = (await s.Schemas.GetVersionAsync(v.SchemaVersionId, ct))?.SchemaId;
                if (sid == schema.Id) count++;
            }
        }
        return new SchemaImpact(breaking, changes, count);
    }
}
