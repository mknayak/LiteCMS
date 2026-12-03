namespace LiteCMS.Core;

// Everything in the tree is an item. Entities are plain mutable classes; repositories
// are responsible for persistence and must never hand out shared instances.

public sealed class Site
{
    public string Id { get; set; } = Ids.New("site");
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string[] Domains { get; set; } = [];
    public string[] Locales { get; set; } = ["en"];
    public string DefaultLocale { get; set; } = "en";
    /// <summary>Site settings as JSON: policy (banned terms), layout (header/footer), SEO defaults.</summary>
    public string Settings { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public Site Clone() => (Site)MemberwiseClone();
}

public enum SchemaKind { Page, Content, Component, Media }
public enum SchemaStatus { Draft, Active, Deprecated }

/// <summary>Identity of a content type. Its definition lives in <see cref="SchemaVersion"/>.</summary>
public sealed class ContentSchema
{
    public string Id { get; set; } = Ids.New("sch");
    /// <summary>Null means a global schema shared across sites.</summary>
    public string? SiteId { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public SchemaKind Kind { get; set; }
    public SchemaStatus Status { get; set; } = SchemaStatus.Draft;
    public string? CurrentVersionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public ContentSchema Clone() => (ContentSchema)MemberwiseClone();
}

/// <summary>A JSON Schema document (fields, x-zones, x-search). Immutable once promoted.</summary>
public sealed class SchemaVersion
{
    public string Id { get; set; } = Ids.New("schv");
    public string SchemaId { get; set; } = "";
    public int VersionNo { get; set; }
    public string Json { get; set; } = "{}";
    public string? GitRef { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? PromotedBy { get; set; }
    public DateTimeOffset? PromotedAt { get; set; }
    public bool IsPromoted => PromotedAt is not null;
    public SchemaVersion Clone() => (SchemaVersion)MemberwiseClone();
}

public enum ItemKind { Folder, Page, Content, Media }

public sealed class Item
{
    public string Id { get; set; } = Ids.New("itm");
    public string SiteId { get; set; } = "";
    public ItemKind Kind { get; set; }
    public string? SchemaId { get; set; }
    public string? ParentId { get; set; }
    public string Slug { get; set; } = "";
    /// <summary>Materialised tree path, e.g. /web/products/cloud-x or /data/testimonial/acme.</summary>
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string? LiveVersionId { get; set; }
    public string? LatestVersionId { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public Item Clone() => (Item)MemberwiseClone();
}

public enum VersionState { Draft, PendingApproval, Approved, Published, Archived }

public sealed class ItemVersion
{
    public string Id { get; set; } = Ids.New("ver");
    public string ItemId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public int VersionNo { get; set; }
    public string Locale { get; set; } = "en";
    public string? SchemaVersionId { get; set; }
    /// <summary>Field data as JSON, validated against the schema version. Pages hold "zones" here.</summary>
    public string Fields { get; set; } = "{}";
    /// <summary>Page metadata as JSON: url, title, description, seo.</summary>
    public string Meta { get; set; } = "{}";
    public VersionState State { get; set; } = VersionState.Draft;
    public string? BasedOnVersionId { get; set; }
    public string ContentHash { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? SubmittedBy { get; set; }
    public string? SubmitNote { get; set; }
    public DateTimeOffset? PublishAt { get; set; }
    public DateTimeOffset? UnpublishAt { get; set; }
    public string? ApprovedBy { get; set; }
    public ItemVersion Clone() => (ItemVersion)MemberwiseClone();
}

public sealed class VersionEvent
{
    public string Id { get; set; } = Ids.New("evt");
    public string VersionId { get; set; } = "";
    public VersionState? FromState { get; set; }
    public VersionState ToState { get; set; }
    public string ActorUserId { get; set; } = "";
    public string? Agent { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset At { get; set; }
}

public enum RefKind { Block, Link, Media }

public sealed record ItemReference(
    string FromVersionId,
    string FromItemId,
    string JsonPath,
    string ToItemId,
    string? PinnedVersionId,
    RefKind Kind);

public enum RouteKind { Canonical, Redirect }

public sealed class Route
{
    public string SiteId { get; set; } = "";
    public string Locale { get; set; } = "en";
    public string Path { get; set; } = "/";
    public string? ItemId { get; set; }
    public RouteKind Kind { get; set; }
    public string? RedirectTo { get; set; }
    public int StatusCode { get; set; } = 200;
    public Route Clone() => (Route)MemberwiseClone();
}

public sealed class Comment
{
    public string Id { get; set; } = Ids.New("cmt");
    public string VersionId { get; set; } = "";
    public string? FieldPath { get; set; }
    public string AuthorId { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public Comment Clone() => (Comment)MemberwiseClone();
}

public enum SchemaRequestStatus { Open, Resolved, Declined }

public sealed class SchemaRequest
{
    public string Id { get; set; } = Ids.New("req");
    public string SiteId { get; set; } = "";
    public string RequestedBy { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? Detail { get; set; }
    public SchemaRequestStatus Status { get; set; } = SchemaRequestStatus.Open;
    public string? Resolution { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public SchemaRequest Clone() => (SchemaRequest)MemberwiseClone();
}

public enum PublishJobStatus { Queued, Running, Succeeded, Failed }

public sealed class PublishJob
{
    public string Id { get; set; } = Ids.New("job");
    public string SiteId { get; set; } = "";
    public string RequestedBy { get; set; } = "";
    public string[] ItemIds { get; set; } = [];
    public bool FullRebuild { get; set; }
    public PublishJobStatus Status { get; set; } = PublishJobStatus.Queued;
    public string? SnapshotId { get; set; }
    public string? Error { get; set; }
    public int PagesWritten { get; set; }
    public int ObjectsReused { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public PublishJob Clone() => (PublishJob)MemberwiseClone();
}

public sealed class Snapshot
{
    public string Id { get; set; } = Ids.New("snap");
    public string SiteId { get; set; } = "";
    public string ManifestKey { get; set; } = "";
    public bool IsLive { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Snapshot Clone() => (Snapshot)MemberwiseClone();
}

// ---------- Identity ----------

public enum Role { Visitor, Author, Approver, Developer, Admin }

public sealed class User
{
    public string Id { get; set; } = Ids.New("usr");
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public User Clone() => (User)MemberwiseClone();
}

/// <summary>A group grants roles. SiteId null = global group (roles apply to every site).</summary>
public sealed class Group
{
    public string Id { get; set; } = Ids.New("grp");
    public string? SiteId { get; set; }
    public string Name { get; set; } = "";
    public Role[] Roles { get; set; } = [];
    public string[] MemberIds { get; set; } = [];
    public Group Clone() => (Group)MemberwiseClone();
}

public sealed class ApiKey
{
    public string Id { get; set; } = Ids.New("key");
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Public lookup part of the token (lcms_{prefix}_{secret}).</summary>
    public string Prefix { get; set; } = "";
    public string SecretHash { get; set; } = "";
    /// <summary>Optional: restrict the key to one site.</summary>
    public string? SiteId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public ApiKey Clone() => (ApiKey)MemberwiseClone();
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public string UserId { get; set; } = "";
    public string? Agent { get; set; }
    public string Action { get; set; } = "";
    public string? SiteId { get; set; }
    public string? ItemId { get; set; }
    public string? VersionId { get; set; }
    public string Outcome { get; set; } = "ok";
    public string? Summary { get; set; }
    /// <summary>Resulting diff as JSON. Never the prompt or conversation.</summary>
    public string? Diff { get; set; }
    public bool Flagged { get; set; }
}

public sealed record OutboxMessage(long Id, string Kind, string Payload, DateTimeOffset CreatedAt);
