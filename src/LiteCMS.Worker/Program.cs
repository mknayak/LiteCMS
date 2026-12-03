using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LiteCMS.Hosting;
using LiteCMS.Worker;

// Worker host: drains the outbox (search indexing), runs scheduled publishes, and cleans up.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddLiteCms(builder.Configuration);
builder.Services.AddHostedService<OutboxWorker>();
builder.Services.AddHostedService<ScheduleWorker>();
builder.Services.AddHostedService<EmbeddingWorker>();
builder.Services.AddHostedService<AuthHousekeepingWorker>();
// Webhooks: signed, retried, SSRF-guarded deliveries.
var allowLocalWebhooks = string.Equals(builder.Configuration["LiteCMS:Webhooks:AllowLocalHttp"], "true", StringComparison.OrdinalIgnoreCase);
builder.Services.AddSingleton<LiteCMS.Services.Webhooks.IWebhookSender>(_ => new SafeWebhookSender(allowLocalWebhooks));
builder.Services.AddSingleton(sp => new LiteCMS.Services.Webhooks.WebhookDispatcher(sp.GetRequiredService<LiteCMS.Repository.IStore>(),
    sp.GetRequiredService<LiteCMS.Core.IClock>(), sp.GetRequiredService<LiteCMS.Services.Auth.ISecretProtector>(),
    sp.GetRequiredService<LiteCMS.Services.Webhooks.IWebhookSender>(), allowLocalWebhooks));
builder.Services.AddHostedService<WebhookWorker>();
await builder.Build().RunAsync();
