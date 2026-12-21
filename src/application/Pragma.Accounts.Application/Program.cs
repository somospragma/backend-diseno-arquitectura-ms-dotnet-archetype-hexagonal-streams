using Pragma.Accounts.Application;
using Pragma.Accounts.Infrastructure.Api;
//#if (bian)
using Pragma.Accounts.Infrastructure.Api.Bian; // profile:bian
//#endif
using Pragma.Accounts.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddAccountsKeyVault(builder.Configuration);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = ApiServiceCollectionExtensions.MaxRequestBodyBytes;
});
builder.Services
    .AddAccountsApi(builder.Configuration)
    .AddAccountsUseCases()
    .AddAccountsAdapters(builder.Configuration)
    .AddAccountsObservability(builder.Configuration);

var app = builder.Build();
if (builder.Configuration.GetValue<bool>("Persistence:AutoMigrate"))
{
    // Local development only; real environments run the migration bundle (see docs/runbooks/migrations.md).
    await app.Services.ApplyPersistenceMigrationsAsync().ConfigureAwait(false);
}

app.UseAccountsApiPipeline();
app.MapAccountsPlatformEndpoints();
app.MapAccountEndpoints();
//#if (bian)
app.MapBianCurrentAccountEndpoints(); // profile:bian
//#endif
await app.RunAsync().ConfigureAwait(false);
