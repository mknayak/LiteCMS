using System.Data.Common;
using LiteCMS.Core;
using LiteCMS.Publishing;
using LiteCMS.Publishing.FileSystem;
using LiteCMS.Repository;
using LiteCMS.Repository.PostgreSql;
using LiteCMS.Search;
using LiteCMS.Search.Db;
using LiteCMS.Search.Vector;
using LiteCMS.Services;
using LiteCMS.Services.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LiteCMS.Hosting;

/// <summary>
/// The one place implementations are chosen (hosts only, per the dependency rules):
/// PostgreSQL store and search, file-system publish target, publish compiler.
/// Shared by LiteCMS.MCP and LiteCMS.Worker (linked source file).
/// </summary>
public static class HostComposition
{
    public static IServiceCollection AddLiteCms(this IServiceCollection services, IConfiguration config)
    {
        var connectionString = config.GetConnectionString("LiteCMS")
            ?? throw new InvalidOperationException("Set ConnectionStrings:LiteCMS (appsettings.json or LITECMS__ env).");
        var section = config.GetSection("LiteCMS");
        var cms = new CmsOptions
        {
            AuthoringBaseUrl = section["AuthoringBaseUrl"] ?? "http://localhost:5080",
            PreviewSigningKey = section["PreviewSigningKey"] ?? "dev-only-change-me",
            // People sign in with OAuth. Personal API keys are a development convenience, off unless configured.
            AllowPersonalApiKeys = string.Equals(section["Auth:AllowPersonalApiKeys"], "true", StringComparison.OrdinalIgnoreCase),
            PersonalKeysSkipStepUp = string.Equals(section["Auth:PersonalKeysSkipStepUp"], "true", StringComparison.OrdinalIgnoreCase),
            AllowLocalWebhooks = string.Equals(section["Webhooks:AllowLocalHttp"], "true", StringComparison.OrdinalIgnoreCase),
            // Agent review: on for sites that don't say otherwise only when configured (site settings.review.enabled wins).
            ReviewEnabledByDefault = string.Equals(section["Review:Enabled"], "true", StringComparison.OrdinalIgnoreCase),
        };
        if (int.TryParse(section["Review:ModelTimeoutSeconds"], out var rts) && rts > 0) cms.ReviewModelTimeout = TimeSpan.FromSeconds(rts);
        // The organisation's key for review scoring (not a Studio user's key). Without one, review fails closed: drafts go to an Approver.
        var reviewKey = section["Review:AnthropicApiKey"] ?? config["LITECMS_REVIEW_API_KEY"];
        var anthropic = new LiteCMS.AI.AnthropicOptions
        {
            ApiKey = reviewKey ?? "",
            Model = section["Review:Model"] ?? config["LITECMS_REVIEW_MODEL"] ?? "claude-sonnet-5-5",
            BaseUrl = section["Review:AnthropicBaseUrl"] ?? "https://api.anthropic.com",
        };
        var publishing = new PublishingOptions
        {
            PublicBaseUrl = section["PublicBaseUrl"],
            RenderHtml = !string.Equals(section["RenderHtml"], "false", StringComparison.OrdinalIgnoreCase),
            WidelySharedThreshold = int.TryParse(section["WidelySharedThreshold"], out var wst) ? wst : 100,
        };
        var publishRoot = section["PublishRoot"] ?? Path.Combine(AppContext.BaseDirectory, "published");

        services.AddSingleton<DbDataSource>(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IStore>(sp => new PgStore(sp.GetRequiredService<DbDataSource>()));
        services.AddSingleton(sp => new PgSearch(sp.GetRequiredService<DbDataSource>(), section["TextSearchConfig"] ?? "english"));
        services.AddSingleton<ISearchIndexer>(sp => sp.GetRequiredService<PgSearch>());

        // Hybrid search (Phase 2): local ONNX embeddings + pgvector, merged with keyword search by rank fusion.
        // Without model files or the pgvector extension, search stays keyword-only.
        var emb = section.GetSection("Embeddings");
        var modelPath = emb["ModelPath"] ?? "../../models/bge-small-en-v1.5/model.onnx";
        var vocabPath = emb["VocabPath"] ?? Path.Combine(Path.GetDirectoryName(modelPath) ?? ".", "vocab.txt");
        var modelId = emb["ModelId"] ?? "bge-small-en-v1.5";
        var embeddingsOn = !string.Equals(emb["Enabled"], "false", StringComparison.OrdinalIgnoreCase) && File.Exists(modelPath) && File.Exists(vocabPath);
        if (embeddingsOn)
        {
            services.AddSingleton<IEmbedder>(_ => new OnnxEmbedder(modelPath, vocabPath, modelId));
            services.AddSingleton<IVectorStore>(sp => new PgVectorStore(sp.GetRequiredService<DbDataSource>(), modelId));
            services.AddSingleton(sp => new EmbeddingBackfill(sp.GetRequiredService<IVectorStore>(), sp.GetRequiredService<IEmbedder>()));
        }
        services.AddSingleton(sp => new HybridSearchService(
            sp.GetRequiredService<PgSearch>(), sp.GetRequiredService<PgSearch>(),
            sp.GetService<IVectorStore>(), sp.GetService<IEmbedder>()));
        services.AddSingleton<ISearchService>(sp => sp.GetRequiredService<HybridSearchService>());
        services.AddSingleton<ISimilaritySearch>(sp => sp.GetRequiredService<HybridSearchService>());
        services.AddSingleton(new FileSystemPublishTarget(publishRoot));
        services.AddSingleton<IPublishTarget>(sp => sp.GetRequiredService<FileSystemPublishTarget>());
        services.AddSingleton(publishing);
        services.AddSingleton(cms);
        services.AddSingleton<PublishCompiler>();
        services.AddSingleton<IPublisher>(sp => sp.GetRequiredService<PublishCompiler>());
        // Recoverable secrets (TOTP, webhook signing keys) are encrypted with Data Protection. MCP host and Worker share the keys.
        var keysPath = section["DataProtectionKeysPath"] ?? section["Auth:DataProtectionKeysPath"] ?? Path.Combine(AppContext.BaseDirectory, "keys");
        services.AddDataProtection().SetApplicationName("LiteCMS").PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.AddSingleton(sp =>
        {
            var ctx = ActivatorUtilities.CreateInstance<CmsContext>(sp);
            ctx.Secrets = sp.GetRequiredService<ISecretProtector>();
            if (!string.IsNullOrWhiteSpace(anthropic.ApiKey))
                ctx.ReviewModel = new LiteCMS.AI.AnthropicReviewModel(new HttpClient { Timeout = TimeSpan.FromSeconds(120) }, anthropic);
            return ctx;
        });
        services.AddSingleton<Authenticator>();
        services.AddSingleton<OutboxProcessor>();
        services.AddSingleton<ScheduledPublisher>();

        // Use cases: one class per use case, all stateless over CmsContext.
        foreach (var type in typeof(CmsContext).Assembly.GetExportedTypes())
            if (type is { IsClass: true, IsAbstract: false } && type.Namespace?.StartsWith("LiteCMS.Services", StringComparison.Ordinal) == true
                && type.GetConstructors().Any(c => c.GetParameters() is [{ ParameterType: var p }] && p == typeof(CmsContext)))
                services.AddSingleton(type);
        return services;
    }
}

public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _p = provider.CreateProtector("LiteCMS.Secrets.v1");
    public string Protect(byte[] secret) => Convert.ToBase64String(_p.Protect(secret));
    public byte[] Unprotect(string protectedSecret) => _p.Unprotect(Convert.FromBase64String(protectedSecret));
}
