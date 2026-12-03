using System.Data.Common;
using LiteCMS.Core;
using LiteCMS.Publishing;
using LiteCMS.Publishing.FileSystem;
using LiteCMS.Repository;
using LiteCMS.Repository.PostgreSql;
using LiteCMS.Search;
using LiteCMS.Search.Db;
using LiteCMS.Services;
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
        };
        var publishing = new PublishingOptions
        {
            PublicBaseUrl = section["PublicBaseUrl"],
            RenderHtml = !string.Equals(section["RenderHtml"], "false", StringComparison.OrdinalIgnoreCase),
        };
        var publishRoot = section["PublishRoot"] ?? Path.Combine(AppContext.BaseDirectory, "published");

        services.AddSingleton<DbDataSource>(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IStore>(sp => new PgStore(sp.GetRequiredService<DbDataSource>()));
        services.AddSingleton(sp => new PgSearch(sp.GetRequiredService<DbDataSource>(), section["TextSearchConfig"] ?? "english"));
        services.AddSingleton<ISearchService>(sp => sp.GetRequiredService<PgSearch>());
        services.AddSingleton<ISearchIndexer>(sp => sp.GetRequiredService<PgSearch>());
        services.AddSingleton(new FileSystemPublishTarget(publishRoot));
        services.AddSingleton<IPublishTarget>(sp => sp.GetRequiredService<FileSystemPublishTarget>());
        services.AddSingleton(publishing);
        services.AddSingleton(cms);
        services.AddSingleton<PublishCompiler>();
        services.AddSingleton<IPublisher>(sp => sp.GetRequiredService<PublishCompiler>());
        services.AddSingleton<CmsContext>();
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
