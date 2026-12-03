using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LiteCMS.Hosting;
using LiteCMS.Worker;

// Worker host: drains the outbox (search indexing), runs scheduled publishes, and cleans up.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddLiteCms(builder.Configuration);
builder.Services.AddHostedService<OutboxWorker>();
builder.Services.AddHostedService<ScheduleWorker>();
await builder.Build().RunAsync();
